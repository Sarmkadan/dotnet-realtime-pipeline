#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetRealtimePipeline.Services;

using DotNetRealtimePipeline.Domain.Enums;
using System;

/// <summary>
/// Point-in-time diagnostic snapshot of a <see cref="StreamProcessor"/>.
/// </summary>
/// <param name="StageName">Name of the pipeline stage the processor serves.</param>
/// <param name="State">Lifecycle state at the time of the snapshot.</param>
/// <param name="TotalProcessed">Number of data points processed successfully.</param>
/// <param name="TotalFailed">Number of data points that failed processing.</param>
/// <param name="PendingCount">Number of items waiting in the ingress channel.</param>
public sealed record StreamProcessorDiagnostics(
    string StageName,
    StreamProcessorState State,
    long TotalProcessed,
    long TotalFailed,
    int PendingCount);

/// <summary>
/// Point-in-time diagnostic snapshot of a <see cref="WindowAggregator"/>.
/// </summary>
/// <param name="WindowType">The windowing strategy in use.</param>
/// <param name="WindowSizeMs">Window size in milliseconds.</param>
/// <param name="SlideSizeMs">Slide interval in milliseconds.</param>
/// <param name="OpenWindows">Number of windows that have not been emitted yet.</param>
public sealed record WindowAggregatorDiagnostics(
    WindowType WindowType,
    long WindowSizeMs,
    long SlideSizeMs,
    int OpenWindows);

/// <summary>
/// Point-in-time buffer and flow-control diagnostics for one or more pipeline stages.
/// </summary>
/// <param name="Capacity">Maximum buffer capacity.</param>
/// <param name="CurrentFill">Items currently buffered.</param>
/// <param name="DroppedCount">Items dropped by backpressure handling.</param>
public sealed record BackpressureDiagnostics(
    long Capacity,
    long CurrentFill,
    long DroppedCount)
{
    /// <summary>Gets the buffer fill as a percentage of capacity (0 when capacity is zero).</summary>
    public double FillPercent => Capacity > 0 ? Math.Round(CurrentFill * 100d / Capacity, 2) : 0d;
}

/// <summary>
/// Point-in-time diagnostic snapshot of a <see cref="CheckpointManager"/>.
/// </summary>
/// <param name="LastOffset">Offset of the most recent checkpoint commit, or -1 if none.</param>
/// <param name="LastCheckpointUtc">UTC time of the most recent checkpoint commit, or <see langword="null"/> if none.</param>
/// <param name="StageCount">Number of stages with a committed checkpoint.</param>
public sealed record CheckpointDiagnostics(
    long LastOffset,
    DateTimeOffset? LastCheckpointUtc,
    int StageCount);
