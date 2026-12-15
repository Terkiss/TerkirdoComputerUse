using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using TerkirdoComputer.Core;
using TerkirdoComputer.Rest;

namespace TerkirdoComputer.Windows;

public sealed class TooManyWaitersException(string message) : InvalidOperationException(message);

public sealed class VisionWaitReactionSpec
{
    public required string ActionType { get; init; }
    public required Dictionary<string, object?> Args { get; init; }
    public bool UseMatchedCentroid { get; init; }
    public string? CentroidLabel { get; init; }
    public double OffsetX { get; init; }
    public double OffsetY { get; init; }
}

/// <summary>
/// Pillar 1 (v2.0.0 — Tool #23 wait_for / POST /api/vision/wait):
/// Synchronous high-frequency (up to 240Hz, default 120Hz) zero-allocation pixel/hash/centroid signal reflex engine.
/// Polls strictly OUTSIDE ActionLock via <see cref="DxgiFrameLease"/> + <see cref="CompiledProbePlan"/> + <c>Option 2A</c>
/// <see cref="StaticFrameKey"/> short-circuiting, materializing <see cref="VisionProbeResult"/> once inside the terminal
/// lease scope strictly prior to <c>reactStartTicks</c>.
/// </summary>
public static class VisionWaitService
{
    public const int MaxConcurrentWaiters = 4;
    private static readonly SemaphoreSlim WaitConcurrencyGate = new(MaxConcurrentWaiters, MaxConcurrentWaiters);

    [ThreadStatic]
    internal static long ThreadStaticShortCircuitCount;

    public static VisionWaitResult WaitSync(
        AutomationService automationService,
        string? app,
        int? pid,
        string? display,
        string? coordinateSpace,
        IReadOnlyList<PointProbeSpec> points,
        IReadOnlyList<RegionProbeSpec> regions,
        int? pollHz,
        int? timeoutMs,
        string? matchMode,
        int? consecutiveHits,
        VisionWaitReactionSpec? onMatch,
        Func<string, Dictionary<string, object?>, ToolCallResult>? lockedReactionDispatcher = null,
        CancellationToken cancellationToken = default,
        int? imageWidth = null,
        int? imageHeight = null) =>
        WaitAsync(
            automationService,
            app,
            pid,
            display,
            coordinateSpace,
            points,
            regions,
            pollHz,
            timeoutMs,
            matchMode,
            consecutiveHits,
            onMatch,
            lockedReactionDispatcher,
            cancellationToken,
            imageWidth,
            imageHeight).GetAwaiter().GetResult();

    public static async Task<VisionWaitResult> WaitAsync(
        AutomationService automationService,
        string? app,
        int? pid,
        string? display,
        string? coordinateSpace,
        IReadOnlyList<PointProbeSpec> points,
        IReadOnlyList<RegionProbeSpec> regions,
        int? pollHz,
        int? timeoutMs,
        string? matchMode,
        int? consecutiveHits,
        VisionWaitReactionSpec? onMatch,
        Func<string, Dictionary<string, object?>, ToolCallResult>? lockedReactionDispatcher = null,
        CancellationToken cancellationToken = default,
        int? imageWidth = null,
        int? imageHeight = null)
    {
        var cfg = OcuConfig.GetEffectiveValues();
        int defaultPollHz = cfg.TryGetValue("vision.waitPollHz", out var phz) && phz is int iPhz ? iPhz : 120;
        int defaultTimeoutMs = cfg.TryGetValue("vision.waitTimeoutMs", out var wto) && wto is int iWto ? iWto : 5000;

        int effectivePollHz = pollHz ?? defaultPollHz;
        if (effectivePollHz < 1 || effectivePollHz > 240)
        {
            throw new ArgumentException("poll_hz must be between 1 and 240.");
        }

        int effectiveTimeoutMs = timeoutMs ?? defaultTimeoutMs;
        if (effectiveTimeoutMs < 10 || effectiveTimeoutMs > 60_000)
        {
            throw new ArgumentException("timeout_ms must be between 10 and 60000.");
        }

        string normMatchMode = string.IsNullOrWhiteSpace(matchMode) ? "all" : matchMode.Trim().ToLowerInvariant();
        if (normMatchMode is not ("all" or "any"))
        {
            throw new ArgumentException($"Invalid match_mode '{matchMode}'. Valid options are: all, any.");
        }

        int effectiveConsecutive = consecutiveHits ?? 1;
        if (effectiveConsecutive < 1 || effectiveConsecutive > 10)
        {
            throw new ArgumentException("consecutive_hits must be between 1 and 10.");
        }

        ValidateWaitPredicates(points, regions, out ulong[] parsedChangedHashes, out _);

        if (onMatch != null)
        {
            ValidateReactionSpec(onMatch);
        }

        // Validate target app/strict PID and 6-value coordinate_space up front BEFORE WaitConcurrencyGate (404 / 400 precedence)
        bool hasTargetApp = !string.IsNullOrWhiteSpace(app) || pid.HasValue;
        Process? resolvedProcess = null;
        bool snapshotClientOnly = false;
        string normSpace;
        if (hasTargetApp)
        {
            resolvedProcess = automationService.ResolveApp(app, pid);
            var currentSnapshot = automationService.GetCurrentSnapshot(app, pid);
            snapshotClientOnly = currentSnapshot?.ClientOnly == true;
            normSpace = CoordinateTransform.ParseCoordinateSpace(
                coordinateSpace,
                defaultSpace: snapshotClientOnly ? "client" : "window");
        }
        else
        {
            normSpace = CoordinateTransform.ParseCoordinateSpace(coordinateSpace, defaultSpace: "screen");
            if (normSpace is "window" or "client")
            {
                throw new ArgumentException($"coordinate_space '{normSpace}' requires a target application ('app' or 'pid').");
            }
        }

        bool gateAcquired = await WaitConcurrencyGate.WaitAsync(0, cancellationToken).ConfigureAwait(false);
        if (!gateAcquired)
        {
            throw new TooManyWaitersException($"Maximum concurrent wait_for operations ({MaxConcurrentWaiters}) exceeded.");
        }

        try
        {
            NativeMethods.EnsurePerMonitorDpiAwareness();

            IntPtr cachedHwnd = IntPtr.Zero;
            if (resolvedProcess != null)
            {
                cachedHwnd = WindowManager.GetTargetHwnd(resolvedProcess);
                if (cachedHwnd == IntPtr.Zero)
                {
                    cachedHwnd = resolvedProcess.MainWindowHandle;
                }
            }

            // Resolve 6-value coordinate_space & compile ROI specs UP FRONT before entering the hot 120-240Hz poll loop
            // so warm steady-state ticks maintain 0 B/poll heap allocation and never call CursorService.
            var (captureSpace, liveOriginX, liveOriginY, liveContainerW, liveContainerH, resolvedBasis, _, _) =
                ScreenProbe.ResolveProbeSpaceContext(
                    automationService,
                    resolvedProcess,
                    cachedHwnd,
                    hasTargetApp,
                    snapshotClientOnly,
                    display,
                    normSpace);

            CompiledProbePlan plan = ScreenProbe.CompileSpecsForSpace(
                points,
                regions,
                normSpace,
                captureSpace,
                hasTargetApp,
                liveOriginX,
                liveOriginY,
                liveContainerW,
                liveContainerH,
                resolvedBasis,
                imageWidth,
                imageHeight);

            string targetDisplay = string.IsNullOrWhiteSpace(display) ? "1" : display.Trim();
            if (!hasTargetApp &&
                !plan.NeedsProjectionBackToRequestedSpace &&
                !string.Equals(targetDisplay, "all", StringComparison.OrdinalIgnoreCase))
            {
                ScreenCapture.ResolveScreenCaptureRect(
                    targetDisplay,
                    plan.BboxOriginX,
                    plan.BboxOriginY,
                    plan.BboxWidth,
                    plan.BboxHeight,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _);
            }

            double intervalMs = 1000.0 / effectivePollHz;
            double ticksPerMs = Stopwatch.Frequency / 1000.0;
            long startTicks = Stopwatch.GetTimestamp();
            long deadlineTicks = startTicks + (long)Math.Round(effectiveTimeoutMs * ticksPerMs);

            ulong[] baselineHashes = plan.Regions.Length > 0 ? new ulong[plan.Regions.Length] : [];
            for (int i = 0; i < baselineHashes.Length; i++)
            {
                baselineHashes[i] = parsedChangedHashes[i];
            }

            bool[] regionMatchedFlags = plan.Regions.Length > 0 ? new bool[plan.Regions.Length] : [];
            bool matchAny = normMatchMode == "any";

            StaticFrameKey lastStaticKey = default;
            bool lastPollMatched = false;
            int pollsExecuted = 0;
            int streak = 0;
            bool matched = false;
            VisionProbeResult? lastProbe = null;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                bool isTerminal = ExecutePollTick(
                    automationService,
                    app,
                    pid,
                    hasTargetApp,
                    ref resolvedProcess,
                    ref cachedHwnd,
                    targetDisplay,
                    normSpace,
                    plan,
                    matchAny,
                    effectiveConsecutive,
                    deadlineTicks,
                    ticksPerMs,
                    baselineHashes,
                    regionMatchedFlags,
                    ref lastStaticKey,
                    ref lastPollMatched,
                    ref pollsExecuted,
                    ref streak,
                    out matched,
                    out lastProbe);

                if (isTerminal)
                {
                    break;
                }

                long nextTick = startTicks + (long)Math.Round(pollsExecuted * intervalMs * ticksPerMs);
                if (nextTick > deadlineTicks)
                {
                    nextTick = deadlineTicks;
                }

                await WaitUntilTimestampCancellableAsync(nextTick, cancellationToken).ConfigureAwait(false);
            }

            double totalElapsedMs = Math.Round((Stopwatch.GetTimestamp() - startTicks) / ticksPerMs, 3);
            string resolvedSpace = lastProbe?.CoordinateSpace ?? normSpace;

            if (!matched)
            {
                return new VisionWaitResult
                {
                    Ok = true,
                    Matched = false,
                    TimedOut = true,
                    ElapsedMs = totalElapsedMs,
                    PollsExecuted = pollsExecuted,
                    CoordinateSpace = resolvedSpace,
                    ReactionExecuted = false,
                    Probe = lastProbe
                };
            }

            var (centroidX, centroidY) = ResolveMatchedCentroid(lastProbe!, regions, regionMatchedFlags, onMatch?.CentroidLabel);

            bool reactionExecuted = false;
            double? reactionLatencyMs = null;
            string? reactionError = null;

            if (onMatch != null && lockedReactionDispatcher != null)
            {
                var reactionArgs = PrepareReactionArgs(
                    onMatch,
                    app,
                    pid,
                    resolvedSpace,
                    centroidX,
                    centroidY,
                    imageWidth,
                    imageHeight,
                    out string? prepError);

                if (prepError != null)
                {
                    reactionError = prepError;
                }
                else
                {
                    long reactStartTicks = Stopwatch.GetTimestamp();
                    var reactRes = await ActionLock.ExecuteAsync(
                        () => lockedReactionDispatcher(onMatch.ActionType, reactionArgs),
                        timeoutMs: 35_000,
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                    reactionLatencyMs = Math.Round((Stopwatch.GetTimestamp() - reactStartTicks) / ticksPerMs, 3);
                    if (reactRes.IsError)
                    {
                        reactionError = reactRes.Content.FirstOrDefault()?.Text ?? "on_match reaction failed.";
                    }
                    else
                    {
                        reactionExecuted = true;
                    }
                }
            }

            return new VisionWaitResult
            {
                Ok = reactionError == null,
                Matched = true,
                TimedOut = false,
                ElapsedMs = totalElapsedMs,
                PollsExecuted = pollsExecuted,
                CoordinateSpace = resolvedSpace,
                MatchedCentroidX = centroidX,
                MatchedCentroidY = centroidY,
                ReactionExecuted = reactionExecuted,
                ReactionLatencyMs = reactionLatencyMs,
                ReactionError = reactionError,
                Probe = lastProbe
            };
        }
        finally
        {
            WaitConcurrencyGate.Release();
        }
    }

    /// <summary>
    /// Synchronous per-tick scope owning stack-only <see cref="DxgiFrameLease"/> (never crosses <c>await</c>).
    /// Materializes <paramref name="terminalProbe"/> once inside <c>using (lease)</c> when <c>matchedNow || timedOutNow</c>.
    /// </summary>
    private static unsafe bool ExecutePollTick(
        AutomationService automationService,
        string? app,
        int? pid,
        bool hasTargetApp,
        ref Process? resolvedProcess,
        ref IntPtr cachedHwnd,
        string targetDisplay,
        string normSpace,
        CompiledProbePlan plan,
        bool matchAny,
        int effectiveConsecutive,
        long deadlineTicks,
        double ticksPerMs,
        ulong[] baselineHashes,
        bool[] regionMatchedFlags,
        ref StaticFrameKey lastStaticKey,
        ref bool lastPollMatched,
        ref int pollsExecuted,
        ref int streak,
        out bool matchedNow,
        out VisionProbeResult? terminalProbe)
    {
        long pollStartTicks = Stopwatch.GetTimestamp();
        int minX = plan.BboxOriginX;
        int minY = plan.BboxOriginY;
        int bboxW = plan.BboxWidth;
        int bboxH = plan.BboxHeight;

        DxgiFrameLease lease = default;
        int screenX = minX;
        int screenY = minY;
        NativeMethods.RECT clientRect = default;

        string captureSpace = plan.CaptureSpace;
        if (hasTargetApp)
        {
            if (cachedHwnd == IntPtr.Zero ||
                !NativeMethods.IsWindow(cachedHwnd) ||
                NativeMethods.IsIconic(cachedHwnd) ||
                !NativeMethods.IsWindowVisible(cachedHwnd))
            {
                resolvedProcess = automationService.ResolveApp(app, pid);
                cachedHwnd = WindowManager.GetTargetHwnd(resolvedProcess);
                if (cachedHwnd == IntPtr.Zero)
                {
                    cachedHwnd = resolvedProcess.MainWindowHandle;
                }
            }

            if (captureSpace == "client")
            {
                if (!NativeMethods.TryGetClientScreenRect(cachedHwnd, out clientRect))
                {
                    throw new InvalidOperationException("Target window client area is unavailable (window may be minimized or closed).");
                }

                _ = ScreenCapture.TryAcquireWindowRegionLease(
                    cachedHwnd,
                    clientOnly: true,
                    minX,
                    minY,
                    bboxW,
                    bboxH,
                    fastNonBlocking: true,
                    out lease,
                    out screenX,
                    out screenY);
            }
            else if (captureSpace == "window")
            {
                _ = ScreenCapture.TryAcquireWindowRegionLease(
                    cachedHwnd,
                    clientOnly: false,
                    minX,
                    minY,
                    bboxW,
                    bboxH,
                    fastNonBlocking: true,
                    out lease,
                    out screenX,
                    out screenY);
            }
            else
            {
                _ = DxgiCapture.TryAcquireRegionLease(minX, minY, bboxW, bboxH, IntPtr.Zero, 0u, out lease);
            }
        }
        else
        {
            if (plan.NeedsProjectionBackToRequestedSpace ||
                string.Equals(targetDisplay, "all", StringComparison.OrdinalIgnoreCase))
            {
                _ = DxgiCapture.TryAcquireRegionLease(minX, minY, bboxW, bboxH, IntPtr.Zero, 0u, out lease);
            }
            else
            {
                _ = ScreenCapture.TryAcquireScreenRegionLease(
                    targetDisplay,
                    minX,
                    minY,
                    bboxW,
                    bboxH,
                    fastNonBlocking: true,
                    out lease,
                    out screenX,
                    out screenY);
            }
        }

        if (lease.IsValid)
        {
            using (lease)
            {
                return EvaluateLeasePollCore(
                    in lease,
                    screenX,
                    screenY,
                    normSpace,
                    plan,
                    matchAny,
                    effectiveConsecutive,
                    deadlineTicks,
                    pollStartTicks,
                    ticksPerMs,
                    baselineHashes,
                    regionMatchedFlags,
                    ref lastStaticKey,
                    ref lastPollMatched,
                    ref pollsExecuted,
                    ref streak,
                    out matchedNow,
                    out terminalProbe);
            }
        }

        // Fallback GDI / PrintWindow path: reset StaticFrameKey so non-DXGI captures never skip via FrameGeneration
        lastStaticKey = default;
        Bitmap? capturedBitmap = null;

        if (hasTargetApp)
        {
            var windowBounds = resolvedProcess != null ? automationService.GetWindowBounds(resolvedProcess, null, cachedHwnd) : null;
            if (captureSpace == "client")
            {
                capturedBitmap = ScreenCapture.CaptureWindowRawBitmap(
                    windowBounds,
                    cachedHwnd,
                    minX,
                    minY,
                    bboxW,
                    bboxH,
                    clientOnly: true,
                    fastNonBlocking: true);

                capturedBitmap ??= ScreenCapture.CaptureAbsoluteScreenRectBitmap(
                    clientRect.Left + minX,
                    clientRect.Top + minY,
                    bboxW,
                    bboxH,
                    fastNonBlocking: true);
            }
            else if (captureSpace == "window")
            {
                capturedBitmap = ScreenCapture.CaptureWindowRawBitmap(
                    windowBounds,
                    cachedHwnd,
                    minX,
                    minY,
                    bboxW,
                    bboxH,
                    clientOnly: false,
                    fastNonBlocking: true);

                if (capturedBitmap == null && windowBounds != null)
                {
                    capturedBitmap = ScreenCapture.CaptureAbsoluteScreenRectBitmap(
                        (int)Math.Round(windowBounds.X) + minX,
                        (int)Math.Round(windowBounds.Y) + minY,
                        bboxW,
                        bboxH,
                        fastNonBlocking: true);
                }
            }
            else
            {
                capturedBitmap = ScreenCapture.CaptureAbsoluteScreenRectBitmap(minX, minY, bboxW, bboxH, fastNonBlocking: true);
            }
        }
        else
        {
            if (plan.NeedsProjectionBackToRequestedSpace ||
                string.Equals(targetDisplay, "all", StringComparison.OrdinalIgnoreCase))
            {
                capturedBitmap = ScreenCapture.CaptureAbsoluteScreenRectBitmap(minX, minY, bboxW, bboxH, fastNonBlocking: true);
            }
            else
            {
                capturedBitmap = ScreenCapture.CaptureScreenRegionBitmap(targetDisplay, minX, minY, bboxW, bboxH, fastNonBlocking: true);
            }
        }

        if (capturedBitmap == null)
        {
            throw new InvalidOperationException("Unable to capture target surface for probe_screen (window may be minimized or unavailable).");
        }

        using (capturedBitmap)
        {
            int bmpW = capturedBitmap.Width;
            int bmpH = capturedBitmap.Height;
            var lockRect = new Rectangle(0, 0, bmpW, bmpH);
            var data = capturedBitmap.LockBits(lockRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                bool isFirstPoll = pollsExecuted == 0;
                bool pollMatched = ScreenProbe.EvaluateWaitPollPointer(
                    data.Scan0,
                    bmpW,
                    bmpH,
                    data.Stride,
                    plan,
                    isFirstPoll,
                    matchAny,
                    baselineHashes,
                    regionMatchedFlags);

                pollsExecuted++;
                lastPollMatched = pollMatched;
                streak = pollMatched ? streak + 1 : 0;

                matchedNow = streak >= effectiveConsecutive;
                bool timedOutNow = !matchedNow && Stopwatch.GetTimestamp() >= deadlineTicks;
                if (matchedNow || timedOutNow)
                {
                    double pollElapsedMs = (Stopwatch.GetTimestamp() - pollStartTicks) / ticksPerMs;
                    terminalProbe = ScreenProbe.MaterializeProbeResultFromPointer(
                        data.Scan0,
                        bmpW,
                        bmpH,
                        data.Stride,
                        plan,
                        normSpace,
                        pollElapsedMs);
                    return true;
                }

                terminalProbe = null;
                return false;
            }
            finally
            {
                capturedBitmap.UnlockBits(data);
            }
        }
    }

    internal static bool EvaluateLeasePollCore(
        scoped in DxgiFrameLease lease,
        int screenX,
        int screenY,
        string normSpace,
        CompiledProbePlan plan,
        bool matchAny,
        int effectiveConsecutive,
        long deadlineTicks,
        long pollStartTicks,
        double ticksPerMs,
        ulong[] baselineHashes,
        bool[] regionMatchedFlags,
        ref StaticFrameKey lastStaticKey,
        ref bool lastPollMatched,
        ref int pollsExecuted,
        ref int streak,
        out bool matchedNow,
        out VisionProbeResult? terminalProbe)
    {
        var currentKey = new StaticFrameKey(
            lease.MonitorKey,
            lease.FrameGeneration,
            screenX,
            screenY,
            lease.RoiWidth,
            lease.RoiHeight,
            normSpace);

        // Option 2A Static-Frame Short-Circuit: 0 pixel reads, 0 FNV-1a ops, 0 B heap alloc
        if (pollsExecuted >= 1 &&
            currentKey.FrameGeneration != 0 &&
            currentKey == lastStaticKey)
        {
            ThreadStaticShortCircuitCount++;
            pollsExecuted++;
            streak = lastPollMatched ? streak + 1 : 0;
        }
        else
        {
            bool isFirstPoll = pollsExecuted == 0;
            bool pollMatched = ScreenProbe.EvaluateWaitPollPointer(
                lease.RoiPtr,
                lease.RoiWidth,
                lease.RoiHeight,
                lease.Stride,
                plan,
                isFirstPoll,
                matchAny,
                baselineHashes,
                regionMatchedFlags);
            GC.KeepAlive(lease.Buffer);

            pollsExecuted++;
            lastStaticKey = currentKey;
            lastPollMatched = pollMatched;
            streak = pollMatched ? streak + 1 : 0;
        }

        matchedNow = streak >= effectiveConsecutive;
        bool timedOutNow = !matchedNow && Stopwatch.GetTimestamp() >= deadlineTicks;
        if (matchedNow || timedOutNow)
        {
            double pollElapsedMs = (Stopwatch.GetTimestamp() - pollStartTicks) / ticksPerMs;
            terminalProbe = ScreenProbe.MaterializeProbeResultFromPointer(
                lease.RoiPtr,
                lease.RoiWidth,
                lease.RoiHeight,
                lease.Stride,
                plan,
                normSpace,
                pollElapsedMs);
            GC.KeepAlive(lease.Buffer);
            return true;
        }

        terminalProbe = null;
        return false;
    }

    internal static bool ExecuteSlotRingPollTickForTest(
        DxgiFrameSlotRing ring,
        object syncLock,
        int roiX,
        int roiY,
        int roiWidth,
        int roiHeight,
        int screenX,
        int screenY,
        string normSpace,
        CompiledProbePlan plan,
        bool matchAny,
        int effectiveConsecutive,
        long deadlineTicks,
        ulong[] baselineHashes,
        bool[] regionMatchedFlags,
        ref StaticFrameKey lastStaticKey,
        ref bool lastPollMatched,
        ref int pollsExecuted,
        ref int streak,
        out bool matchedNow,
        out VisionProbeResult? terminalProbe)
    {
        long pollStartTicks = Stopwatch.GetTimestamp();
        double ticksPerMs = Stopwatch.Frequency / 1000.0;

        DxgiFrameLease lease;
        lock (syncLock)
        {
            if (!ring.TryAcquireLeaseLocked(roiX, roiY, roiWidth, roiHeight, out lease))
            {
                matchedNow = false;
                terminalProbe = null;
                return false;
            }
        }

        using (lease)
        {
            return EvaluateLeasePollCore(
                in lease,
                screenX,
                screenY,
                normSpace,
                plan,
                matchAny,
                effectiveConsecutive,
                deadlineTicks,
                pollStartTicks,
                ticksPerMs,
                baselineHashes,
                regionMatchedFlags,
                ref lastStaticKey,
                ref lastPollMatched,
                ref pollsExecuted,
                ref streak,
                out matchedNow,
                out terminalProbe);
        }
    }

    private static void ValidateWaitPredicates(
        IReadOnlyList<PointProbeSpec> points,
        IReadOnlyList<RegionProbeSpec> regions,
        out ulong[] parsedChangedHashes,
        out bool[] isInitialHashBaseline)
    {
        int pCount = points?.Count ?? 0;
        int rCount = regions?.Count ?? 0;

        if (pCount + rCount < 1)
        {
            throw new ArgumentException("wait_for requires at least one predicate in 'points' or 'regions'.");
        }

        if (pCount > ScreenProbe.MaxPoints)
        {
            throw new ArgumentException($"points count ({pCount}) exceeds maximum of {ScreenProbe.MaxPoints}.");
        }

        if (rCount > ScreenProbe.MaxRegions)
        {
            throw new ArgumentException($"regions count ({rCount}) exceeds maximum of {ScreenProbe.MaxRegions}.");
        }

        for (int i = 0; i < pCount; i++)
        {
            var pt = points![i];
            if (string.IsNullOrWhiteSpace(pt.ExpectedHex))
            {
                throw new ArgumentException($"wait_for points[{i}] requires 'expected_hex' to evaluate a match condition.");
            }
            _ = ScreenProbe.ParseHexColor(pt.ExpectedHex, $"points[{i}].expected_hex");
        }

        parsedChangedHashes = rCount > 0 ? new ulong[rCount] : [];
        isInitialHashBaseline = rCount > 0 ? new bool[rCount] : [];

        for (int i = 0; i < rCount; i++)
        {
            var reg = regions![i];
            bool hasTargetColor = !string.IsNullOrWhiteSpace(reg.TargetHex);
            if (hasTargetColor)
            {
                _ = ScreenProbe.ParseHexColor(reg.TargetHex!, $"regions[{i}].target_hex");
            }

            if (reg.MinMatchCount.HasValue && reg.MinMatchCount.Value < 0)
            {
                throw new ArgumentException($"regions[{i}].min_match_count must be >= 0.");
            }

            if (reg.MinMatchRatio.HasValue &&
                (!double.IsFinite(reg.MinMatchRatio.Value) || reg.MinMatchRatio.Value < 0.0 || reg.MinMatchRatio.Value > 1.0))
            {
                throw new ArgumentException($"regions[{i}].min_match_ratio must be between 0.0 and 1.0.");
            }

            if ((reg.MinMatchCount.HasValue || reg.MinMatchRatio.HasValue) && !hasTargetColor)
            {
                throw new ArgumentException($"regions[{i}] specifies min_match_count/min_match_ratio and therefore requires 'target_hex'.");
            }

            bool hasHashChange = !string.IsNullOrWhiteSpace(reg.ChangedFromHash);
            if (hasHashChange)
            {
                string rawHash = reg.ChangedFromHash!.Trim();
                if (string.Equals(rawHash, "initial", StringComparison.OrdinalIgnoreCase))
                {
                    isInitialHashBaseline[i] = true;
                }
                else
                {
                    string hexPart = rawHash.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? rawHash[2..] : rawHash;
                    if (hexPart.Length is < 1 or > 16 ||
                        !ulong.TryParse(hexPart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong parsedHash))
                    {
                        throw new ArgumentException($"Invalid changed_from_hash '{reg.ChangedFromHash}' on regions[{i}]. Expected 'initial' or 64-bit hex '0x...'.");
                    }
                    parsedChangedHashes[i] = parsedHash;
                }
            }

            if (!hasTargetColor && !hasHashChange)
            {
                throw new ArgumentException(
                    $"wait_for regions[{i}] requires at least one condition ('target_hex' with optional min_match_count/min_match_ratio, or 'changed_from_hash').");
            }
        }
    }

    private static void ValidateReactionSpec(VisionWaitReactionSpec spec)
    {
        if (string.Equals(spec.ActionType, "wait_for", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Nested 'wait_for' inside on_match is forbidden.");
        }

        if (spec.ActionType is not ("click" or "move_mouse" or "press_key" or "drag" or "scroll" or "batch_actions" or "release_inputs" or "execute_timeslices"))
        {
            throw new ArgumentException(
                $"Unsupported on_match action '{spec.ActionType}'. Valid options: click, move_mouse, press_key, drag, scroll, batch_actions, release_inputs, execute_timeslices.");
        }

        if (!double.IsFinite(spec.OffsetX) || !double.IsFinite(spec.OffsetY))
        {
            throw new ArgumentException("on_match offset_x and offset_y must be finite numbers.");
        }

        if (spec.Args.TryGetValue("humanize", out var rawHum) && rawHum != null)
        {
            _ = HumanizedPhysics.ResolveProfile(rawHum);
        }
    }

    private static (double? CentroidX, double? CentroidY) ResolveMatchedCentroid(
        VisionProbeResult probe,
        IReadOnlyList<RegionProbeSpec> regions,
        bool[] regionMatchedFlags,
        string? preferredLabel)
    {
        if (!string.IsNullOrWhiteSpace(preferredLabel))
        {
            for (int i = 0; i < probe.Regions.Count; i++)
            {
                if (string.Equals(probe.Regions[i].Label, preferredLabel, StringComparison.OrdinalIgnoreCase))
                {
                    var r = probe.Regions[i];
                    if (r.CentroidX.HasValue && r.CentroidY.HasValue)
                    {
                        return (r.CentroidX.Value, r.CentroidY.Value);
                    }
                    return (Math.Round(r.X + (r.Width / 2.0), 2), Math.Round(r.Y + (r.Height / 2.0), 2));
                }
            }
        }

        for (int i = 0; i < probe.Regions.Count; i++)
        {
            if (i < regionMatchedFlags.Length && regionMatchedFlags[i])
            {
                var r = probe.Regions[i];
                if (r.CentroidX.HasValue && r.CentroidY.HasValue)
                {
                    return (r.CentroidX.Value, r.CentroidY.Value);
                }
            }
        }

        for (int i = 0; i < probe.Regions.Count; i++)
        {
            if (i < regionMatchedFlags.Length && regionMatchedFlags[i])
            {
                var r = probe.Regions[i];
                return (Math.Round(r.X + (r.Width / 2.0), 2), Math.Round(r.Y + (r.Height / 2.0), 2));
            }
        }

        return (null, null);
    }

    private static Dictionary<string, object?> PrepareReactionArgs(
        VisionWaitReactionSpec spec,
        string? defaultApp,
        int? defaultPid,
        string resolvedCoordinateSpace,
        double? centroidX,
        double? centroidY,
        int? explicitImageWidth,
        int? explicitImageHeight,
        out string? error)
    {
        error = null;
        var args = new Dictionary<string, object?>(spec.Args, StringComparer.OrdinalIgnoreCase);
        args.Remove("type");
        args.Remove("use_matched_centroid");
        args.Remove("useMatchedCentroid");
        args.Remove("target");
        args.Remove("offset_x");
        args.Remove("offsetX");
        args.Remove("offset_y");
        args.Remove("offsetY");

        if (spec.ActionType == "press_key" &&
            args.TryGetValue("action", out var actVal) &&
            string.Equals(actVal?.ToString()?.Trim(), "press_key", StringComparison.OrdinalIgnoreCase))
        {
            args.Remove("action");
        }
        else if (spec.ActionType != "press_key")
        {
            args.Remove("action");
        }

        bool hasApp = args.TryGetValue("app", out var aVal) && !string.IsNullOrWhiteSpace(aVal?.ToString());
        bool hasPid = args.TryGetValue("pid", out var pVal) && pVal != null;
        if (!hasApp && !hasPid)
        {
            if (!string.IsNullOrWhiteSpace(defaultApp))
            {
                args["app"] = defaultApp;
            }
            if (defaultPid.HasValue)
            {
                args["pid"] = defaultPid.Value;
            }
        }

        if (!args.ContainsKey("coordinate_space") && !args.ContainsKey("coordinateSpace"))
        {
            args["coordinate_space"] = resolvedCoordinateSpace;
        }

        if (string.Equals(resolvedCoordinateSpace, "image", StringComparison.OrdinalIgnoreCase))
        {
            if (explicitImageWidth.HasValue && !args.ContainsKey("image_width") && !args.ContainsKey("imageWidth"))
            {
                args["image_width"] = explicitImageWidth.Value;
            }
            if (explicitImageHeight.HasValue && !args.ContainsKey("image_height") && !args.ContainsKey("imageHeight"))
            {
                args["image_height"] = explicitImageHeight.Value;
            }
        }

        if (!args.ContainsKey("skip_snapshot") && !args.ContainsKey("skipSnapshot"))
        {
            args["skip_snapshot"] = true;
        }

        if (spec.UseMatchedCentroid)
        {
            if (!centroidX.HasValue || !centroidY.HasValue)
            {
                error = "on_match requested @centroid / use_matched_centroid, but no matched region centroid was available.";
                return args;
            }

            double finalX = Math.Round(centroidX.Value + spec.OffsetX, 2);
            double finalY = Math.Round(centroidY.Value + spec.OffsetY, 2);

            if (spec.ActionType == "drag")
            {
                args["to_x"] = finalX;
                args["to_y"] = finalY;
            }
            else
            {
                args["x"] = finalX;
                args["y"] = finalY;
            }
        }

        return args;
    }

    private static async Task WaitUntilTimestampCancellableAsync(long targetTicks, CancellationToken cancellationToken)
    {
        PrecisionTimer.EnsureInitialized();
        long spinThresholdTicks = (long)(Stopwatch.Frequency * 0.0020); // 2.0ms
        long asyncYieldThresholdTicks = (long)(Stopwatch.Frequency * 0.020); // 20.0ms

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long remaining = targetTicks - Stopwatch.GetTimestamp();
            if (remaining <= 0)
            {
                return;
            }

            if (remaining > asyncYieldThresholdTicks)
            {
                double remMs = remaining * 1000.0 / Stopwatch.Frequency;
                await Task.Delay(Math.Max(1, (int)(remMs - 16.0)), cancellationToken).ConfigureAwait(false);
            }
            else if (remaining > spinThresholdTicks)
            {
                PrecisionTimer.SleepOneMillisecondHighRes();
            }
            else
            {
                Thread.SpinWait(20);
            }
        }
    }
}
