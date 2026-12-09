using System.Diagnostics;
using System.Reflection;
using DotNetRealtimePipeline.Constants;
using DotNetRealtimePipeline.Data.Repositories;
using DotNetRealtimePipeline.Domain.Enums;
using DotNetRealtimePipeline.Domain.Models;
using DotNetRealtimePipeline.Services;
using FluentAssertions;
using Moq;
using Xunit;

namespace DotNetRealtimePipeline.Tests;

/// <summary>
/// Contains unit tests for the diagnostic <c>ToString</c> output, <c>DebuggerDisplay</c> attributes,
/// and aggregated <see cref="PipelineStatus"/> snapshots of the core pipeline classes.
/// </summary>
public class CoreDiagnosticsTests
{
    private static PipelineConfig CreateConfig() => new(1, "DiagnosticsPipeline", "1.0")
    {
        MaxBufferSize = 10
    };

    private static StreamProcessor CreateStreamProcessor(string? stageName = null)
    {
        var config = CreateConfig();
        var processing = new DataProcessingService(new Mock<IDataPointRepository>().Object, config);
        var backpressure = new BackpressureService();

        return stageName is null
            ? new StreamProcessor(processing, backpressure, config)
            : new StreamProcessor(processing, backpressure, config, stageName);
    }

    /// <summary>
    /// Verifies that a new StreamProcessor reports its default stage, Created state and zero counters.
    /// </summary>
    [Fact]
    public void StreamProcessorToString_BeforeStart_ContainsStageStateAndCounters()
    {
        // Arrange & Act
        using var processor = CreateStreamProcessor();
        var text = processor.ToString();

        // Assert
        text.Should().Contain("StreamProcessor");
        text.Should().Contain($"Stage = {PipelineConstants.StageName_Ingestion}");
        text.Should().Contain("State = Created");
        text.Should().Contain("Processed = 0");
        text.Should().Contain("Failed = 0");
        text.Should().Contain("Pending = 0");
    }

    /// <summary>
    /// Verifies that a custom stage name and the Running state appear in StreamProcessor diagnostics after consumers start.
    /// </summary>
    [Fact]
    public async Task StreamProcessorToString_AfterStartWithCustomStage_ReportsStageAndRunningState()
    {
        // Arrange
        using var processor = CreateStreamProcessor(PipelineConstants.StageName_Validation);

        // Act
        processor.StartConsumers(1);
        var text = processor.ToString();
        var diagnostics = processor.GetDiagnostics();
        await processor.StopAsync();

        // Assert
        text.Should().Contain($"Stage = {PipelineConstants.StageName_Validation}");
        text.Should().Contain("State = Running");
        diagnostics.StageName.Should().Be(PipelineConstants.StageName_Validation);
        diagnostics.State.Should().Be(StreamProcessorState.Running);
        processor.State.Should().Be(StreamProcessorState.Stopped);
    }

    /// <summary>
    /// Verifies that StreamProcessor exposes a DebuggerDisplay attribute referencing its key fields.
    /// </summary>
    [Fact]
    public void StreamProcessor_HasDebuggerDisplayWithStageAndState()
    {
        // Arrange & Act
        var attribute = typeof(StreamProcessor).GetCustomAttribute<DebuggerDisplayAttribute>();

        // Assert
        attribute.Should().NotBeNull();
        attribute!.Value.Should().Contain("{StageName}").And.Contain("{State}");
    }

    /// <summary>
    /// Verifies that WindowAggregator reports window type, size, slide and the open window count, and updates after ingestion.
    /// </summary>
    [Fact]
    public void WindowAggregatorToString_ReportsTypeSizeAndOpenWindows()
    {
        // Arrange
        var aggregator = new WindowAggregator(1000, 1000, WindowType.Tumbling);

        // Act
        var before = aggregator.ToString();
        aggregator.Add(new DataPoint(1, 500, 1.0, "source"));
        var after = aggregator.ToString();

        // Assert
        before.Should().Contain("Type = Tumbling").And.Contain("SizeMs = 1000").And.Contain("SlideMs = 1000").And.Contain("OpenWindows = 0");
        after.Should().Contain("OpenWindows = 1");
        aggregator.GetDiagnostics().Should().Be(new WindowAggregatorDiagnostics(WindowType.Tumbling, 1000, 1000, 1));
    }

    /// <summary>
    /// Verifies that BackpressureHandler reports capacity, current fill and dropped count for a stage.
    /// </summary>
    [Fact]
    public async Task BackpressureHandlerToString_ReportsCapacityFillAndDroppedCount()
    {
        // Arrange
        var service = new BackpressureService();
        service.CreateContext(PipelineConstants.StageName_Ingestion, 10);
        service.TryAddToBuffer(PipelineConstants.StageName_Ingestion, 10).Should().BeTrue();
        // Backpressure activates only once an add is rejected on overflow.
        service.TryAddToBuffer(PipelineConstants.StageName_Ingestion, 1).Should().BeFalse();
        service.IsBackpressured(PipelineConstants.StageName_Ingestion).Should().BeTrue();

        using var handler = new BackpressureHandler(service);

        // Act
        var allowed = await handler.TryAcquireAsync(PipelineConstants.StageName_Ingestion, BackpressureStrategy.DropNewest);
        var text = handler.ToString();
        var diagnostics = handler.GetDiagnostics(PipelineConstants.StageName_Ingestion);

        // Assert
        allowed.Should().BeFalse();
        text.Should().Contain("Stages = 1").And.Contain("Capacity = 10").And.Contain("CurrentFill = 10").And.Contain("Dropped = 1");
        diagnostics.Should().Be(new BackpressureDiagnostics(10, 10, 1));
        diagnostics.FillPercent.Should().Be(100d);
    }

    /// <summary>
    /// Verifies that CheckpointManager reports the last offset and checkpoint time, and that both update after a commit.
    /// </summary>
    [Fact]
    public async Task CheckpointManagerToString_ReportsLastOffsetAndCheckpointTime()
    {
        // Arrange
        using var manager = new CheckpointManager();

        // Act
        var before = manager.ToString();
        await manager.CommitAsync(PipelineConstants.StageName_Ingestion, 42);
        var after = manager.ToString();

        // Assert
        before.Should().Contain("LastOffset = -1").And.Contain("LastCheckpointUtc = none");
        after.Should().Contain("Stages = 1").And.Contain("LastOffset = 42");
        after.Should().NotContain("LastCheckpointUtc = none");
        manager.LastCheckpointUtc.Should().NotBeNull();
        manager.GetDiagnostics().LastOffset.Should().Be(42);
    }

    /// <summary>
    /// Verifies that the pipeline status snapshot aggregates diagnostics from every attached component.
    /// </summary>
    [Fact]
    public async Task PipelineGetStatus_WithAttachedComponents_AggregatesDiagnosticFields()
    {
        // Arrange
        var config = CreateConfig();
        var backpressure = new BackpressureService();
        backpressure.CreateContext(PipelineConstants.StageName_Ingestion, 10);

        var orchestrator = new PipelineOrchestrator(
            new DataProcessingService(new Mock<IDataPointRepository>().Object, config),
            new WindowingService(config),
            new MetricsService(new Mock<IMetricsRepository>().Object),
            backpressure,
            new QueryService(new Mock<IDataPointRepository>().Object, new Mock<IMetricsRepository>().Object),
            config);

        using var processor = new StreamProcessor(
            new DataProcessingService(new Mock<IDataPointRepository>().Object, config),
            backpressure,
            config);
        var aggregator = new WindowAggregator(1000, 1000, WindowType.Tumbling);
        using var handler = new BackpressureHandler(backpressure);
        using var checkpoints = new CheckpointManager();
        await checkpoints.CommitAsync(PipelineConstants.StageName_Ingestion, 7);

        orchestrator.AttachDiagnostics(processor, aggregator, handler, checkpoints);

        // Act
        var status = orchestrator.GetStatus();
        var text = status.ToString();

        // Assert
        status.Stream.Should().Be(new StreamProcessorDiagnostics(
            PipelineConstants.StageName_Ingestion, StreamProcessorState.Created, 0, 0, 0));
        status.Window.Should().Be(new WindowAggregatorDiagnostics(WindowType.Tumbling, 1000, 1000, 0));
        status.Backpressure.Should().Be(new BackpressureDiagnostics(10, 0, 0));
        status.Checkpoint!.LastOffset.Should().Be(7);

        text.Should().Contain("Stream = Ingestion/Created")
            .And.Contain("Window = Tumbling (SizeMs = 1000, OpenWindows = 0)")
            .And.Contain("Backpressure = (Capacity = 10, CurrentFill = 0, Dropped = 0)")
            .And.Contain("Checkpoint = (LastOffset = 7");
    }

    /// <summary>
    /// Verifies that a status snapshot without attached components reports them as absent.
    /// </summary>
    [Fact]
    public void PipelineGetStatus_WithoutAttachedComponents_LeavesDiagnosticsNull()
    {
        // Arrange
        var config = CreateConfig();
        var orchestrator = new PipelineOrchestrator(
            new DataProcessingService(new Mock<IDataPointRepository>().Object, config),
            new WindowingService(config),
            new MetricsService(new Mock<IMetricsRepository>().Object),
            new BackpressureService(),
            new QueryService(new Mock<IDataPointRepository>().Object, new Mock<IMetricsRepository>().Object),
            config);

        // Act
        var status = orchestrator.GetStatus();

        // Assert
        status.Stream.Should().BeNull();
        status.Window.Should().BeNull();
        status.Backpressure.Should().BeNull();
        status.Checkpoint.Should().BeNull();
        status.ToString().Should().Contain("PipelineStatus").And.Contain("Running = False").And.NotContain("Stream = ");
    }
}
