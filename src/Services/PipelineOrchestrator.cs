#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetRealtimePipeline.Services;

using DotNetRealtimePipeline.Constants;
using DotNetRealtimePipeline.Domain.Models;
using Microsoft.Extensions.Hosting;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Orchestrates the entire data processing pipeline.
/// Coordinates multiple services and manages the flow of data through stages.
/// </summary>
public class PipelineOrchestrator : IAsyncDisposable
{
    private const int DrainBatchSize = 100;
    private const int IdlePollDelayMs = 100;

    private readonly DataProcessingService _processingService;
    private readonly WindowingService _windowingService;
    private readonly MetricsService _metricsService;
    private readonly BackpressureService _backpressureService;
    private readonly QueryService _queryService;
    private readonly PipelineConfig _config;

    private volatile bool _isRunning;
    private volatile bool _drainRequested;
    private volatile StreamProcessor? _streamProcessor;
    private volatile WindowAggregator? _windowAggregator;
    private volatile BackpressureHandler? _backpressureHandler;
    private volatile CheckpointManager? _checkpointManager;
    private bool _disposed;
    private readonly Queue<DataPoint> _incomingDataQueue = new();
    private long _totalProcessed;
    private long _totalFailed;
    private readonly TaskCompletionSource<bool> _loopCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PipelineOrchestrator(
        DataProcessingService processingService,
        WindowingService windowingService,
        MetricsService metricsService,
        BackpressureService backpressureService,
        QueryService queryService,
        PipelineConfig config)
    {
        _processingService = processingService ?? throw new ArgumentNullException(nameof(processingService));
        _windowingService = windowingService ?? throw new ArgumentNullException(nameof(windowingService));
        _metricsService = metricsService ?? throw new ArgumentNullException(nameof(metricsService));
        _backpressureService = backpressureService ?? throw new ArgumentNullException(nameof(backpressureService));
        _queryService = queryService ?? throw new ArgumentNullException(nameof(queryService));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>
    /// Starts the pipeline orchestrator.
    /// </summary>
    /// <returns>A task that represents the asynchronous start operation.</returns>
    public async Task StartAsync()
    {
        if (_isRunning) return;

        _isRunning = true;

        // Initialize backpressure contexts for all stages
        foreach (var stage in _config.Stages)
        {
            _backpressureService.CreateContext(stage.StageName, _config.MaxBufferSize);
        }

        // Ensure the Windowing stage has a context even if the configured stages
        // do not include one (the processing loop uses it directly). The default
        // configuration already contains a "Windowing" stage, so guard against
        // creating a duplicate context, which would throw.
        if (_backpressureService.GetContext(PipelineConstants.StageName_Windowing) is null)
        {
            _backpressureService.CreateContext(PipelineConstants.StageName_Windowing, _config.MaxBufferSize);
        }

        // Start processing loop
        _ = ProcessingLoopAsync();

        await Task.CompletedTask;
    }

    /// <summary>
    /// Stops the pipeline orchestrator, performing a graceful drain of any
    /// in-flight items and windows with a default five-second timeout.
    /// </summary>
    /// <returns>A task that represents the asynchronous stop operation.</returns>
    public async Task StopAsync()
    {
        await DrainAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Stops accepting new items, drains items already queued for ingestion, flushes
    /// any partially filled tumbling/sliding windows that are still active, and reports
    /// how many items were processed versus dropped during the shutdown.
    /// </summary>
    /// <param name="timeout">
    /// The maximum amount of time to wait for the in-flight queue to drain before the
    /// remaining, unprocessed items are counted as dropped and discarded.
    /// </param>
    /// <returns>A <see cref="DrainResult"/> describing the outcome of the drain.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="timeout"/> is zero or negative.</exception>
    public async Task<DrainResult> DrainAsync(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Drain timeout must be a positive duration.");

        // Stop accepting new items immediately; the processing loop keeps running
        // until the queue is empty or the timeout elapses.
        _drainRequested = true;
        _isRunning = false;

        bool timedOut = false;
        var completedTask = await Task.WhenAny(_loopCompletion.Task, Task.Delay(timeout));
        if (completedTask != _loopCompletion.Task)
            timedOut = true;

        int dropped;
        lock (_incomingDataQueue)
        {
            dropped = _incomingDataQueue.Count;
            _incomingDataQueue.Clear();
        }

        // Flush partial window state (tumbling/sliding windows that never reached
        // their natural completion time) so it is not silently lost on shutdown.
        var flushedWindows = _windowingService.FlushAllWindows();

        // Force a final metrics snapshot so throughput/latency figures reflect
        // everything that was processed up to and including the drain, rather
        // than being cut off mid-interval.
        HealthReport finalHealth = await _metricsService.GenerateHealthReportAsync();

        return new DrainResult
        {
            ItemsProcessed = Interlocked.Read(ref _totalProcessed),
            ItemsFailed = Interlocked.Read(ref _totalFailed),
            ItemsDropped = dropped,
            WindowsFlushed = flushedWindows.Count,
            DataPointsFlushedFromWindows = flushedWindows.Sum(w => w.DataPointCount),
            TimedOut = timedOut,
            FinalHealth = finalHealth
        };
    }

    /// <summary>
    /// Asynchronously releases the resources used by the pipeline, performing a final
    /// drain with a five-second timeout if the pipeline was never explicitly stopped.
    /// </summary>
    /// <returns>A value task representing the asynchronous dispose operation.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        if (_isRunning || !_drainRequested)
        {
            await DrainAsync(TimeSpan.FromSeconds(5));
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Ingests a data point into the pipeline.
    /// </summary>
    /// <param name="dataPoint">The data point to be ingested.</param>
    /// <returns>A task representing the asynchronous operation, returning true if accepted, false otherwise.</returns>
    public virtual async Task<bool> IngestDataPointAsync(DataPoint dataPoint)
    {
        if (dataPoint is null) throw new ArgumentNullException(nameof(dataPoint));
        if (!_isRunning) throw new InvalidOperationException("Pipeline is not running");

        // Check backpressure on ingestion stage
        bool canAdd = _backpressureService.TryAddToBuffer(
            PipelineConstants.StageName_Ingestion,
            1
        );

        if (!canAdd)
        {
            // Apply backpressure
            await _backpressureService.ApplyBackpressureAsync(
                PipelineConstants.StageName_Ingestion,
                Domain.Enums.BackpressureStrategy.Block,
                100
            );
            return false;
        }

        lock (_incomingDataQueue)
        {
            _incomingDataQueue.Enqueue(dataPoint);
        }

        return true;
    }

    /// <summary>
    /// Processes a batch of data points through ingestion, tracking success and failure counts.
    /// </summary>
    /// <param name="dataPoints">The data points to ingest as a batch.</param>
    /// <returns>A <see cref="BatchProcessingResult"/> summarizing the outcome.</returns>
    public virtual async Task<BatchProcessingResult> ProcessBatchDataPointsAsync(List<DataPoint> dataPoints)
    {
        if (dataPoints is null) throw new ArgumentNullException(nameof(dataPoints));

        var result = new BatchProcessingResult();

        foreach (var dataPoint in dataPoints)
        {
            if (await IngestDataPointAsync(dataPoint))
                result.SuccessfulCount++;
            else
                result.FailedCount++;
        }

        return result;
    }

    /// <summary>
    /// Gets the query service used for retrieving and analyzing processed data.
    /// </summary>
    /// <returns>The <see cref="QueryService"/> instance associated with this pipeline.</returns>
    public QueryService GetQueryService() => _queryService;

    /// <summary>
    /// Registers the component instances whose diagnostics are aggregated into <see cref="GetStatus"/>.
    /// The orchestrator does not own these components; pass <see langword="null"/> to detach one.
    /// </summary>
    /// <param name="streamProcessor">The stream processor serving the ingestion stage, if any.</param>
    /// <param name="windowAggregator">The window aggregator used for windowed output, if any.</param>
    /// <param name="backpressureHandler">The handler that applies flow control for the ingestion stage, if any.</param>
    /// <param name="checkpointManager">The checkpoint manager tracking stage offsets, if any.</param>
    public void AttachDiagnostics(
        StreamProcessor? streamProcessor = null,
        WindowAggregator? windowAggregator = null,
        BackpressureHandler? backpressureHandler = null,
        CheckpointManager? checkpointManager = null)
    {
        _streamProcessor = streamProcessor;
        _windowAggregator = windowAggregator;
        _backpressureHandler = backpressureHandler;
        _checkpointManager = checkpointManager;
    }

    /// <summary>
    /// Gets a point-in-time status snapshot of the pipeline and its attached components.
    /// Safe to call from any thread while the pipeline is running; the returned object is not updated afterwards.
    /// </summary>
    /// <returns>The <see cref="PipelineStatus"/> object representing the current status.</returns>
    public PipelineStatus GetStatus()
    {
        int pending;
        lock (_incomingDataQueue)
        {
            pending = _incomingDataQueue.Count;
        }

        // Read each volatile reference once so the snapshot is internally consistent.
        var processor = _streamProcessor;
        var window = _windowAggregator;
        var handler = _backpressureHandler;
        var checkpoints = _checkpointManager;

        return new PipelineStatus
        {
            IsRunning = _isRunning,
            TotalDataPointsProcessed = Interlocked.Read(ref _totalProcessed),
            TotalDataPointsFailed = Interlocked.Read(ref _totalFailed),
            PendingItemsInQueue = pending,
            ConfigurationName = _config.PipelineName,
            ConfigurationVersion = _config.Version,
            BackpressureStatus = _backpressureService.GetSystemStatus(),
            Timestamp = DateTime.UtcNow,
            Stream = processor?.GetDiagnostics(),
            Window = window?.GetDiagnostics(),
            Backpressure = handler?.GetDiagnostics(PipelineConstants.StageName_Ingestion),
            Checkpoint = checkpoints?.GetDiagnostics()
        };
    }

    /// <summary>
    /// Gets the current health report.
    /// </summary>
    /// <returns>A task representing the asynchronous health check, returning a <see cref="HealthReport"/>.</returns>
    public async Task<HealthReport> GetHealthReportAsync()
    {
        return await _metricsService.GenerateHealthReportAsync();
    }

    /// <summary>
    /// Returns the pipeline-wide throughput in events per second (sliding window).
    /// </summary>
    public double GetThroughput() => _metricsService.GetThroughput();

    /// <summary>
    /// Returns the throughput for a specific pipeline stage in events per second.
    /// </summary>
    public double GetThroughput(string stageName) => _metricsService.GetThroughput(stageName);

    /// <summary>
    /// Gets performance trend analysis.
    /// </summary>
    public async Task<PerformanceTrend> GetPerformanceTrendAsync()
    {
        return await _metricsService.AnalyzePerformanceTrendAsync();
    }

    public override string ToString() =>
        $"PipelineOrchestrator {{ SuccessfulCount = {_totalProcessed}, FailedCount = {_totalFailed}, IsRunning = {_isRunning}, TotalDataPointsProcessed = {_totalProcessed}, TotalDataPointsFailed = {_totalFailed}, PendingItemsInQueue = {_incomingDataQueue.Count} }}";

    // Private processing loop

    private async Task ProcessingLoopAsync()
    {
        var processingTimer = new Stopwatch();
        List<DataPoint> batch = new();
        int batchSize = DrainBatchSize;

        while (_isRunning || _drainRequested)
        {
            try
            {
                // Collect batch of data points
                lock (_incomingDataQueue)
                {
                    while (_incomingDataQueue.Count > 0 && batch.Count < batchSize)
                    {
                        batch.Add(_incomingDataQueue.Dequeue());
                    }
                }

                if (batch.Count == 0)
                {
                    // Once a drain has been requested and the queue is empty, there is
                    // nothing left to process - exit deterministically instead of idling.
                    if (_drainRequested) break;

                    await Task.Delay(IdlePollDelayMs);
                    continue;
                }

                // Process batch
                processingTimer.Restart();
                var results = await _processingService.ProcessBatchAsync(batch);
                processingTimer.Stop();

                // Record metrics
                foreach (var result in results)
                {
                    _metricsService.RecordProcessingTime(result.ProcessingTimeMs);

                    if (result.Success)
                    {
                        Interlocked.Increment(ref _totalProcessed);
                        _metricsService.RecordThroughput(PipelineConstants.StageName_Output, 1);
                    }
                    else
                        Interlocked.Increment(ref _totalFailed);
                }

                // Update pipeline-wide throughput counter once per batch
                long successCount = results.Count(r => r.Success);
                if (successCount > 0)
                    _metricsService.RecordThroughput(successCount);

                // Window the processed data
                var dataPoints = new List<DataPoint>();
                foreach (var result in results)
                {
                    if (!result.Success)
                        continue;

                    if (result.GetOutput("DataPointId") is not long id ||
                        result.GetOutput("Timestamp") is not long timestamp ||
                        result.GetOutput("Source") is not string source)
                    {
                        continue;
                    }

                    var value = result.GetOutput("Value") is double v ? v : 0d;
                    var restored = new DataPoint(id, timestamp, value, source);

                    if (result.GetOutput("Quality") is int quality)
                        restored.Quality = quality;

                    dataPoints.Add(restored);
                }

                if (dataPoints.Count > 0)
                {
                    try
                    {
                        // Check window buffer capacity before adding data points
                        bool canAddToWindow = _backpressureService.TryAddToBuffer(
                            PipelineConstants.StageName_Windowing,
                            dataPoints.Count
                        );

                        if (!canAddToWindow)
                        {
                            // Apply backpressure on windowing stage and propagate to source
                            await _backpressureService.ApplyBackpressureAsync(
                                PipelineConstants.StageName_Windowing,
                                Domain.Enums.BackpressureStrategy.Block,
                                100
                            );
                        }

                        try
                        {
                            var emittedWindows = _windowingService.ProcessDataPoints(dataPoints);
                            foreach (var emission in emittedWindows)
                            {
                                // Output window results
                                // Log or further process the emitted window (emission.AggregatedData, emission.Statistics, etc.)
                                System.Diagnostics.Debug.WriteLine($"Emitted Window: ID={emission.WindowId}, Start={emission.StartMs}, End={emission.EndMs}, Count={emission.DataPointCount}");
                            }
                        }
                        finally
                        {
                            // Drain the windowing buffer once the points have been handed
                            // to the windowing service; otherwise the buffer level only ever
                            // grows and the stage becomes permanently backpressured.
                            if (canAddToWindow)
                            {
                                _backpressureService.RemoveFromBuffer(
                                    PipelineConstants.StageName_Windowing,
                                    dataPoints.Count
                                );
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Windowing error: {ex.Message}");
                    }
                }

                // Remove from ingestion buffer
                _backpressureService.RemoveFromBuffer(
                    PipelineConstants.StageName_Ingestion,
                    batch.Count
                );

                batch.Clear();
            }
            catch (Exception ex)
            {
                // Log error and continue
                System.Diagnostics.Debug.WriteLine($"Processing loop error: {ex.Message}");
                await Task.Delay(IdlePollDelayMs);
            }
        }

        _loopCompletion.TrySetResult(true);
    }
}

/// <summary>
/// Describes the outcome of a graceful pipeline shutdown / drain.
/// </summary>
public sealed class DrainResult
{
    /// <summary>Gets the total number of items successfully processed over the pipeline's lifetime, including the drain.</summary>
    public long ItemsProcessed { get; init; }

    /// <summary>Gets the total number of items that failed processing over the pipeline's lifetime, including the drain.</summary>
    public long ItemsFailed { get; init; }

    /// <summary>Gets the number of queued items that were discarded because the drain timeout elapsed before they could be processed.</summary>
    public int ItemsDropped { get; init; }

    /// <summary>Gets the number of active (partial) windows that were force-flushed as part of the drain.</summary>
    public int WindowsFlushed { get; init; }

    /// <summary>Gets the total number of data points contained in the windows that were force-flushed.</summary>
    public int DataPointsFlushedFromWindows { get; init; }

    /// <summary>Gets a value indicating whether the drain timed out before the ingestion queue fully emptied.</summary>
    public bool TimedOut { get; init; }

    /// <summary>Gets the final metrics snapshot captured at the end of the drain, or <see langword="null"/> if none could be generated.</summary>
    public HealthReport? FinalHealth { get; init; }

    /// <summary>
    /// Returns a short human-readable summary of the drain outcome.
    /// </summary>
    /// <returns>A formatted summary string.</returns>
    public override string ToString() =>
        $"Drain[Processed={ItemsProcessed}, Failed={ItemsFailed}, Dropped={ItemsDropped}, " +
        $"WindowsFlushed={WindowsFlushed}, TimedOut={TimedOut}]";
}

/// <summary>
/// Result of processing a batch of data points through the pipeline.
/// </summary>
public sealed class BatchProcessingResult
{
    /// <summary>Gets the number of successfully processed data points in the batch.</summary>
    public int SuccessfulCount { get; set; }
    /// <summary>Gets the number of failed data points in the batch.</summary>
    public int FailedCount { get; set; }
}

/// <summary>
/// Current status of the pipeline.
/// </summary>
public sealed class PipelineStatus
{
    /// <summary>Gets a value indicating whether the pipeline is currently running.</summary>
    public bool IsRunning { get; init; }
    /// <summary>Gets the total number of data points successfully processed.</summary>
    public long TotalDataPointsProcessed { get; init; }
    /// <summary>Gets the total number of data points that failed processing.</summary>
    public long TotalDataPointsFailed { get; init; }
    /// <summary>Gets the number of items currently pending in the incoming queue.</summary>
    public int PendingItemsInQueue { get; init; }
    /// <summary>Gets or sets the name of the pipeline configuration.</summary>
    public string ConfigurationName { get; init; } = "";
    /// <summary>Gets or sets the version of the pipeline configuration.</summary>
    public string ConfigurationVersion { get; init; } = "";
    /// <summary>Gets or sets the timestamp when the status was last updated.</summary>
    public DateTime Timestamp { get; init; }
    /// <summary>Gets or sets the current backpressure system status.</summary>
    public BackpressureSystemStatus BackpressureStatus { get; init; } = new();

    /// <summary>Gets the stream processor diagnostics, or <see langword="null"/> if no processor is attached.</summary>
    public StreamProcessorDiagnostics? Stream { get; init; }

    /// <summary>Gets the window aggregator diagnostics, or <see langword="null"/> if none is attached.</summary>
    public WindowAggregatorDiagnostics? Window { get; init; }

    /// <summary>Gets the ingestion-stage backpressure diagnostics, or <see langword="null"/> if no handler is attached.</summary>
    public BackpressureDiagnostics? Backpressure { get; init; }

    /// <summary>Gets the checkpoint diagnostics, or <see langword="null"/> if no checkpoint manager is attached.</summary>
    public CheckpointDiagnostics? Checkpoint { get; init; }

    /// <summary>
    /// Returns a human-readable representation of the snapshot, including attached component diagnostics.
    /// </summary>
    /// <returns>A formatted string containing the pipeline counters and any attached component diagnostics.</returns>
    public override string ToString()
    {
        var parts = new List<string>
        {
            $"Running = {IsRunning}",
            $"Processed = {TotalDataPointsProcessed}",
            $"Failed = {TotalDataPointsFailed}",
            $"Pending = {PendingItemsInQueue}",
            $"Config = {ConfigurationName} v{ConfigurationVersion}"
        };

        if (Stream is not null)
            parts.Add($"Stream = {Stream.StageName}/{Stream.State} (Processed = {Stream.TotalProcessed}, Failed = {Stream.TotalFailed}, Pending = {Stream.PendingCount})");
        if (Window is not null)
            parts.Add($"Window = {Window.WindowType} (SizeMs = {Window.WindowSizeMs}, OpenWindows = {Window.OpenWindows})");
        if (Backpressure is not null)
            parts.Add($"Backpressure = (Capacity = {Backpressure.Capacity}, CurrentFill = {Backpressure.CurrentFill}, Dropped = {Backpressure.DroppedCount})");
        if (Checkpoint is not null)
            parts.Add($"Checkpoint = (LastOffset = {Checkpoint.LastOffset}, LastCheckpointUtc = {Checkpoint.LastCheckpointUtc?.ToString("O") ?? "none"})");

        return $"PipelineStatus {{ {string.Join(", ", parts)} }}";
    }

    /// <summary>
    /// Gets a short summary of the pipeline status.
    /// </summary>
    /// <returns>A formatted string summarizing the pipeline status.</returns>
    public string GetSummary()
    {
        return $"Pipeline[Running={IsRunning}, Processed={TotalDataPointsProcessed}, " +
               $"Failed={TotalDataPointsFailed}, Pending={PendingItemsInQueue}, " +
               $"Health={BackpressureStatus.GetHealthStatus()}]";
    }
}
