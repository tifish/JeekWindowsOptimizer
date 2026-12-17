using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekTools;
using JeekWindowsOptimizer.Views;
using MsBox.Avalonia.ViewModels;

namespace JeekWindowsOptimizer.Mcp;

internal static class DiskSpaceOperationQueueProbe
{
    public static async Task<string> RunAsync(MainViewModel vm)
    {
        if (vm.IsDiskSpaceActive)
            throw new InvalidOperationException("Wait until the current disk operation/scan finishes.");
        using var status = vm.BeginProbe();
        var trace = new List<string>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Cleanup("A", trace, gate.Task);
        var later = new Cleanup("C", trace, Task.CompletedTask);
        var drive = new DriveOption(Path.GetPathRoot(AppPaths.ProgramDir)!, long.MaxValue, true);
        var failedMove = new Move("B", trace, drive) { RejectCheck = true };
        var moved = new Move("D", trace, drive);
        var restored = new Move("E", trace, drive);
        var jobs = new List<Task>();
        try
        {
            var a = vm.CleanDiskSpaceItemsAsync([first], confirm: false);
            jobs.Add(a);
            await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(vm.IsDiskSpaceBusy && !vm.CanScanDiskSpace, "scan excluded during execution");
            Check(!vm.CleanDiskSpaceItemCommand.CanExecute(first)
                && vm.CleanDiskSpaceItemCommand.CanExecute(later)
                && vm.MoveDiskSpaceItemCommand.CanExecute(moved), "other row commands remain enabled");
            var b = vm.RunRelocationBatchAsync([(failedMove, drive), (moved, drive)]);
            jobs.Add(b);
            var c = vm.CleanDiskSpaceItemsAsync([later], confirm: false);
            jobs.Add(c);
            var e = vm.RestoreDiskSpaceItemDefaultAsync(restored, confirm: false);
            jobs.Add(e);
            Check(failedMove.QueuePosition == 1 && moved.QueuePosition == 2
                && later.QueuePosition == 3 && restored.QueuePosition == 4, "FIFO positions across batch, cleanup and restore");
            Check(moved.IsBusy && !moved.CanMove && !moved.CanCheck
                && !vm.MoveDiskSpaceItemCommand.CanExecute(moved)
                && moved.MoveButtonText == later.CleanButtonText
                && first.CleanButtonText != later.CleanButtonText, "queued rows locked with distinct button labels");
            Check(await vm.CleanDiskSpaceItemsAsync([first, later, later], false) == 0
                && !await vm.MoveDiskSpaceItemAsync(moved, drive, false)
                && vm.OperationQueue.PendingCount == 4, "duplicate requests ignored");
            // A UI selector is disabled, but even an external change must not retarget an approved job.
            moved.SelectedTargetDrive = new DriveOption(@"Z:\", long.MaxValue, false);
            gate.TrySetResult();
            await Task.WhenAll(jobs).WaitAsync(TimeSpan.FromSeconds(15));
            Check(trace.SequenceEqual(new[] { "A", "B", "D", "C", "E" }), "one FIFO worker continues after failure");
            Check((await b) == (1, 1) && await a == 100 && await c == 100 && await e,
                "per-request completion results");
            Check(moved.ExecutedDrive == drive.Root && restored.Restored, "pinned destination and restore action");
            Check(vm.OperationQueue.FailedCount == 1 && vm.OperationQueue.CompletedCount == 5
                && vm.OperationQueue.FreedBytes == 200 && !vm.IsDiskSpaceBusy
                && vm.OperationQueue.PendingCount == 0 && later.QueuePosition == 0
                && moved.QueuePosition == 0, "drain totals and state reset");
            // A request rejected because the row is busy must not relabel the finished operation.
            var finished = moved.StatusText;
            moved.QueuePosition = 1;
            Check(!await moved.RestoreDefaultAsync(), "busy row rejects a new operation");
            moved.QueuePosition = 0;
            Check(finished.Length > 0 && moved.StatusText == finished, "rejected request keeps the finished status");
            var retry = new Cleanup("F", trace, Task.CompletedTask);
            Check(await vm.CleanDiskSpaceItemsAsync([retry], false) == 100
                && vm.OperationQueue.FailedCount == 0 && vm.OperationQueue.CompletedCount == 1,
                "new queue session resets totals");
            var full = new Move("Full", trace, drive) { ScanBytes = long.MaxValue };
            var changed = new Move("Changed", trace, drive) { RefreshSource = @"C:\ChangedSource" };
            var lateChecks = await vm.RunRelocationBatchAsync([(full, drive), (changed, drive)]);
            Check(lateChecks == (0, 2) && full.ExecutedDrive is null && changed.ExecutedDrive is null
                && full.State == DiskSpaceItemState.Failed && changed.State == DiskSpaceItemState.Failed
                && vm.OperationQueue.CompletedCount == 2 && vm.OperationQueue.FailedCount == 2,
                "fresh space and source validation prevents moves");
            return "PASS queue: mixed FIFO, batch order, per-row availability, duplicates, pinned target, move validation failure, continuation, restore, results, rejected request status, idle reset, late space/source checks";
        }
        finally
        {
            gate.TrySetResult();
            await Task.WhenAll(jobs).WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    public static async Task<string> RunPauseAsync(MainWindow window, MainViewModel vm)
    {
        if (vm.IsDiskSpaceActive)
            throw new InvalidOperationException("Wait until the current disk operation/scan finishes.");

        vm.EnsureDiskSpaceItems();
        using var status = vm.BeginProbe();
        var restoreLists = window.CaptureProbeListState(vm);
        var savedTab = vm.SelectedTabIndex;
        var savedSearch = vm.SearchText;
        var savedAllGroups = vm.AllDiskSpaceGroups.ToList();
        var savedDisplayedGroups = vm.DiskSpaceGroups.ToList();

        async Task Layout()
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        }

        var tempDir = Path.Join(Path.GetTempPath(), "JeekCleanupPauseProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        var steppedItems = new List<SteppedCleanup>();
        DelayedCancelCleanup? slowCancel = null;
        var activeTasks = new List<Task>();

        try
        {
            // 1. Verify "Clean checked" button enable/disable rules and re-click prevention.
            var checkedItem = new SteppedCleanup("StepA", stepCount: 2) { IsChecked = true };
            var secondChecked = new SteppedCleanup("StepB", stepCount: 1) { IsChecked = true };
            var uncheckedItem = new SteppedCleanup("UncheckedC", stepCount: 1) { IsChecked = false };
            steppedItems.AddRange([checkedItem, secondChecked, uncheckedItem]);

            vm.SearchText = "";
            vm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
            vm.AllDiskSpaceGroups.Clear();
            vm.AllDiskSpaceGroups.Add(new DiskSpaceGroup("DiskSpaceCleanup", [checkedItem, secondChecked, uncheckedItem]));
            vm.DiskRows.Replace(vm.AllDiskSpaceGroups, restoreExpansion: false);
            vm.SetStatus(static () => "");
            await Layout();

            var cleanBtn = window.FindControl<Button>("CleanCheckedDiskSpaceItemsButton")
                ?? throw new InvalidOperationException("Missing #CleanCheckedDiskSpaceItemsButton");
            var pauseBtn = window.FindControl<Button>("PauseResumeDiskSpaceCleanupButton")
                ?? throw new InvalidOperationException("Missing #PauseResumeDiskSpaceCleanupButton");
            var cancelBtn = window.FindControl<Button>("CancelDiskSpaceCleanupButton")
                ?? throw new InvalidOperationException("Missing #CancelDiskSpaceCleanupButton");

            // Unchecking all items disables CleanChecked even when an unchecked item has reclaimable bytes.
            checkedItem.IsChecked = false;
            secondChecked.IsChecked = false;
            vm.NotifyDiskSpaceTestSummaryRefresh();
            await Layout();
            Check(!vm.CleanCheckedDiskSpaceItemsCommand.CanExecute(null) && !cleanBtn.IsEffectivelyEnabled,
                "Clean checked disabled when no checked items are cleanable");
            Check(!pauseBtn.IsVisible && !cancelBtn.IsVisible, "pause/stop buttons hidden when idle");

            checkedItem.IsChecked = true;
            secondChecked.IsChecked = true;
            // Recompute summary (synthetic items were added directly to AllDiskSpaceGroups).
            vm.NotifyDiskSpaceTestSummaryRefresh();
            await Layout();
            Check(vm.CleanCheckedDiskSpaceItemsCommand.CanExecute(null) && cleanBtn.IsEffectivelyEnabled,
                "Clean checked enabled when checked items are cleanable");

            // 2. Mid-item pause and resume.
            var batchTask = vm.CleanDiskSpaceItemsAsync([checkedItem, secondChecked], confirm: false);
            activeTasks.Add(batchTask);
            await checkedItem.WaitForStepEnteredAsync(1);
            await Layout();

            Check(vm.IsDiskSpaceCleaning && !vm.CleanCheckedDiskSpaceItemsCommand.CanExecute(null)
                && !cleanBtn.IsEffectivelyEnabled, "Clean checked disabled while cleanup is running");
            Check(pauseBtn.IsVisible && cancelBtn.IsVisible && vm.IsDiskSpaceProgressVisible,
                "pause/stop buttons and progress visible while cleaning");

            // Checking another unchecked cleanable item mid-cleanup must NOT re-enable CleanChecked.
            uncheckedItem.IsChecked = true;
            vm.NotifyDiskSpaceTestSummaryRefresh();
            await Layout();
            Check(!vm.CleanCheckedDiskSpaceItemsCommand.CanExecute(null) && !cleanBtn.IsEffectivelyEnabled,
                "Clean checked stays disabled during cleanup even if another item is checked");

            // Pause mid-item!
            vm.TogglePauseDiskSpaceCleanupCommand.Execute(null);
            await Layout();
            Check(vm.IsDiskSpacePaused && vm.OperationQueue.IsPaused && checkedItem.IsPaused,
                "mid-item pause updates queue and current item");
            Check(!vm.IsDiskSpaceProgressIndeterminate, "batch progress stays determinate (no pulsing) when paused");
            Check(!vm.CleanCheckedDiskSpaceItemsCommand.CanExecute(null) && !cleanBtn.IsEffectivelyEnabled,
                "Clean checked stays disabled while paused");
            Check(vm.PauseResumeDiskSpaceCleanupGlyph == "\uE768", "pause button switches to Resume glyph");
            Check(checkedItem.CleanButtonText != checkedItem.WorkingText, "paused row button reflects paused state");

            // Release step 1 so the worker advances to the PauseGate between step 1 and step 2.
            checkedItem.ReleaseStep(1);
            // Step 2 must NOT start while paused.
            await Task.Delay(150);
            Check(!checkedItem.HasEnteredStep(2) && !secondChecked.HasEnteredStep(1),
                "worker stays paused before next step and next item");

            // Resume -> step 2 and secondChecked run to completion.
            vm.TogglePauseDiskSpaceCleanupCommand.Execute(null);
            await Layout();
            Check(!vm.IsDiskSpacePaused && !checkedItem.IsPaused && vm.IsDiskSpaceProgressVisible,
                "resume clears paused state and restores progress");
            await checkedItem.WaitForStepEnteredAsync(2);
            checkedItem.ReleaseStep(2);
            await secondChecked.WaitForStepEnteredAsync(1);
            secondChecked.ReleaseStep(1);
            var freedBatch = await batchTask.WaitAsync(TimeSpan.FromSeconds(10));
            await Layout();

            Check(freedBatch == 200 && !vm.IsDiskSpaceCleaning && !vm.IsDiskSpacePaused
                && !pauseBtn.IsVisible && !cancelBtn.IsVisible, "batch completes cleanly after pause/resume");
            Check(vm.CleanCheckedDiskSpaceItemsCommand.CanExecute(null),
                "Clean checked re-enables after completion because uncheckedItem is now checked and cleanable");

            // 3. Between-item pause (when current item completes without hitting a mid-item pause).
            var firstBetween = new SteppedCleanup("BetweenA", stepCount: 1) { SuppressPauseInside = true };
            var secondBetween = new SteppedCleanup("BetweenB", stepCount: 1);
            steppedItems.AddRange([firstBetween, secondBetween]);
            var betweenTask = vm.CleanDiskSpaceItemsAsync([firstBetween, secondBetween], confirm: false);
            activeTasks.Add(betweenTask);
            await firstBetween.WaitForStepEnteredAsync(1);
            vm.TogglePauseDiskSpaceCleanupCommand.Execute(null);
            firstBetween.ReleaseStep(1);
            await Task.Delay(150);
            Check(firstBetween.State == DiskSpaceItemState.Done && vm.OperationQueue.IsPaused
                && vm.OperationQueue.CurrentItem is null && secondBetween.QueuePosition == 1
                && !secondBetween.HasEnteredStep(1), "queue pauses cleanly between items");
            vm.TogglePauseDiskSpaceCleanupCommand.Execute(null);
            await secondBetween.WaitForStepEnteredAsync(1);
            secondBetween.ReleaseStep(1);
            await betweenTask.WaitAsync(TimeSpan.FromSeconds(10));
            Check(secondBetween.State == DiskSpaceItemState.Done && !vm.OperationQueue.IsRunning,
                "between-item resume finishes remaining items");

            // 4. Cancel while paused mid-item (verifies FileSystemCleaner + partial freed + pending removal).
            var file1 = Path.Join(tempDir, "a.tmp");
            var file2 = Path.Join(tempDir, "b.tmp");
            File.WriteAllBytes(file1, new byte[120]);
            File.WriteAllBytes(file2, new byte[240]);
            var cancelA = new SteppedCleanup("CancelA", stepCount: 2, partialDeleteFile: file1, remainingBytesAfterPartial: 240);
            var cancelB = new SteppedCleanup("CancelB", stepCount: 1);
            steppedItems.AddRange([cancelA, cancelB]);
            var cancelTask = vm.CleanDiskSpaceItemsAsync([cancelA, cancelB], confirm: false);
            activeTasks.Add(cancelTask);
            await cancelA.WaitForStepEnteredAsync(1);
            vm.TogglePauseDiskSpaceCleanupCommand.Execute(null);
            cancelA.ReleaseStep(1);
            await Task.Delay(100);
            Check(vm.IsDiskSpacePaused && cancelB.QueuePosition == 1, "paused before cancel");

            vm.CancelDiskSpaceCleanupCommand.Execute(null);
            var cancelFreed = await cancelTask.WaitAsync(TimeSpan.FromSeconds(10));
            await Layout();
            Check(!vm.IsDiskSpaceBusy && !vm.IsDiskSpacePaused && !vm.IsDiskSpaceCleaning,
                "cancel drains queue to idle");
            Check(cancelA.WasCancelled && cancelA.State == DiskSpaceItemState.Failed
                && cancelA.FreedBytes == 120 && cancelA.SizeBytes == 240 && cancelFreed == 120,
                "cancelled running item reports partial freed bytes and remaining size");
            Check(!cancelB.HasEnteredStep(1) && cancelB.QueuePosition == 0 && cancelB.State == DiskSpaceItemState.Scanned,
                "pending cleanup item removed cleanly without failing");
            Check(vm.OperationQueue.WasCancelled && vm.OperationQueue.CancelledCount == 2,
                "queue reports cancelled counts");

            // 4b. Cancel while actively unwinding shows immediate Stopping UI state and disables Stop/Pause.
            slowCancel = new DelayedCancelCleanup("SlowCancel");
            var pendingAfterSlow = new SteppedCleanup("PendingAfterSlow", stepCount: 1);
            steppedItems.Add(pendingAfterSlow);
            var slowCancelTask = vm.CleanDiskSpaceItemsAsync([slowCancel, pendingAfterSlow], confirm: false);
            activeTasks.Add(slowCancelTask);
            await slowCancel.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Layout();
            Check(vm.OperationQueue.CanCancelCleanup && !vm.OperationQueue.IsCancelling && !slowCancel.IsCancelling,
                "active item is cancellable before Stop is pressed");

            vm.CancelDiskSpaceCleanupCommand.Execute(null);
            await Layout();
            var stoppingText = Localizer.Get("DiskSpaceStopping");
            var stoppingStatus = string.Format(Localizer.Get("DiskSpaceStoppingOperation"), slowCancel.Name);
            Check(vm.OperationQueue.IsCancelling && slowCancel.IsCancelling
                && !vm.OperationQueue.CanCancelCleanup && !vm.OperationQueue.CanPause && !vm.OperationQueue.CanResume
                && !cancelBtn.IsEffectivelyEnabled && !pauseBtn.IsEffectivelyEnabled,
                "Stop immediately enters IsCancelling and disables Stop/Pause while item unwinds");
            Check(slowCancel.CleanButtonText == stoppingText && slowCancel.StatusText == stoppingText
                && vm.StatusMessage == stoppingStatus,
                "row button, row status, and footer status immediately show Stopping state");
            Check(pendingAfterSlow.QueuePosition == 0 && !pendingAfterSlow.HasEnteredStep(1),
                "pending cleanup items are removed immediately when Stop is pressed");

            slowCancel.FinishUnwind.TrySetResult();
            await slowCancelTask.WaitAsync(TimeSpan.FromSeconds(10));
            await Layout();
            Check(!vm.OperationQueue.IsCancelling && !slowCancel.IsCancelling && !vm.IsDiskSpaceBusy
                && slowCancel.WasCancelled,
                "IsCancelling clears once the cancelled item finishes unwinding");

            // 5. ServiceCacheCleanup waits before stopping services and never pauses while services are stopped.
            using var svcGate = new PauseGate();
            var stoppedServices = new List<string>();
            var restartedServices = new List<string>();
            svcGate.Pause();
            var svcTask = Task.Run(() =>
            {
                using var _ = PauseGate.Enter(svcGate);
                return ServiceCacheCleanup.WithServicesStopped(
                    ["svc1"],
                    CancellationToken.None,
                    _ => true,
                    name => { stoppedServices.Add(name); return new(name, ServiceStopOutcome.Stopped, [], null); },
                    name => { restartedServices.Add(name); return true; },
                    () =>
                    {
                        // Even if Pause is requested while service is stopped, WaitCurrentIfPaused is suppressed.
                        svcGate.Pause();
                        PauseGate.WaitCurrentIfPaused(CancellationToken.None);
                        return 42L;
                    });
            });
            await Task.Delay(100);
            Check(stoppedServices.Count == 0, "ServiceCacheCleanup pauses before stopping services");
            svcGate.Resume();
            Check(await svcTask.WaitAsync(TimeSpan.FromSeconds(5)) == 42L
                && stoppedServices.SequenceEqual(["svc1"]) && restartedServices.SequenceEqual(["svc1"]),
                "ServiceCacheCleanup completes and restarts services without stalling while paused");

            return "PASS pause: clean-checked disabled when empty/running/paused/re-checked, mid-item pause/resume, between-item pause/resume, cancel-while-paused with partial measurement & pending removal, ServiceCacheCleanup pause safety, and live toolbar button visibility";
        }
        finally
        {
            vm.OperationQueue.CancelCleanup();
            vm.OperationQueue.Resume();
            foreach (var item in steppedItems)
                item.ReleaseAll();
            slowCancel?.FinishUnwind.TrySetResult();
            if (activeTasks.Count > 0)
            {
                try { await Task.WhenAll(activeTasks).WaitAsync(TimeSpan.FromSeconds(10)); }
                catch { /* best-effort drain before restoring groups and tempDir */ }
            }
            vm.AllDiskSpaceGroups.Clear();
            vm.AllDiskSpaceGroups.AddRange(savedAllGroups);
            vm.DiskRows.Replace(savedDisplayedGroups, restoreExpansion: false);
            vm.SearchText = savedSearch;
            vm.SelectedTabIndex = savedTab;
            vm.NotifyDiskSpaceTestSummaryRefresh();
            await restoreLists();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    public static async Task<string> RunProgressAsync(MainWindow window, MainViewModel vm)
    {
        if (vm.IsDiskSpaceActive)
            throw new InvalidOperationException("Wait until the current disk operation/scan finishes.");

        vm.EnsureDiskSpaceItems();
        using var status = vm.BeginProbe();
        var restoreLists = window.CaptureProbeListState(vm);
        var savedTab = vm.SelectedTabIndex;
        var savedSearch = vm.SearchText;
        var savedAllGroups = vm.AllDiskSpaceGroups.ToList();
        var savedDisplayedGroups = vm.DiskSpaceGroups.ToList();

        async Task Layout()
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        }

        async Task WaitUntilAsync(Func<bool> predicate, string failureMessage, int timeoutMs = 5000)
        {
            var deadline = Environment.TickCount64 + timeoutMs;
            while (!predicate())
            {
                if (Environment.TickCount64 > deadline)
                    throw new InvalidOperationException("FAIL: " + failureMessage);
                await Task.Delay(25);
            }
        }

        var tempDir = Path.Join(Path.GetTempPath(), "JeekCleanupProgressProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        ByteProgressCleanup? byteItem = null;
        StepProgressCleanup? stepItem = null;
        ElapsedOnlyCleanup? elapsedItem = null;
        ProgressRelocation? relocItem = null;
        var activeTasks = new List<Task>();

        try
        {
            byteItem = new ByteProgressCleanup("ByteItem", tempDir);
            stepItem = new StepProgressCleanup("StepItem", totalSteps: 4);
            elapsedItem = new ElapsedOnlyCleanup("ElapsedItem");
            var drive = new DriveOption(Path.GetPathRoot(AppPaths.ProgramDir)!, long.MaxValue, true);
            relocItem = new ProgressRelocation("RelocItem", drive);

            vm.SearchText = "";
            vm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
            vm.AllDiskSpaceGroups.Clear();
            vm.AllDiskSpaceGroups.Add(new DiskSpaceGroup("DiskSpaceCleanup", [byteItem, stepItem, elapsedItem]));
            vm.AllDiskSpaceGroups.Add(new DiskSpaceGroup(DiskSpaceRelocationItem.UserFolderRelocationGroup, [relocItem]));
            vm.DiskRows.Replace(vm.AllDiskSpaceGroups, restoreExpansion: false);
            await Layout();

            var toolbarBar = window.FindControl<ProgressBar>("DiskSpaceToolbarProgressBar")
                ?? throw new InvalidOperationException("Missing #DiskSpaceToolbarProgressBar");
            var toolbarText = window.FindControl<TextBlock>("DiskSpaceToolbarProgressText")
                ?? throw new InvalidOperationException("Missing #DiskSpaceToolbarProgressText");
            var progressBanner = window.FindControl<Border>("DiskSpaceProgressBanner")
                ?? throw new InvalidOperationException("Missing #DiskSpaceProgressBanner");
            var progressTitleText = window.FindControl<TextBlock>("DiskSpaceProgressTitleText")
                ?? throw new InvalidOperationException("Missing #DiskSpaceProgressTitleText");
            var progressQueueBadgeText = window.FindControl<TextBlock>("DiskSpaceProgressQueueBadgeText")
                ?? throw new InvalidOperationException("Missing #DiskSpaceProgressQueueBadgeText");
            var progressStatsText = window.FindControl<TextBlock>("DiskSpaceProgressStatsText")
                ?? throw new InvalidOperationException("Missing #DiskSpaceProgressStatsText");
            var progressDetailText = window.FindControl<TextBlock>("DiskSpaceProgressDetailText")
                ?? throw new InvalidOperationException("Missing #DiskSpaceProgressDetailText");
            var itemsControl = window.FindControl<ItemsControl>("DiskSpaceGroupsItemsControl")
                ?? throw new InvalidOperationException("Missing #DiskSpaceGroupsItemsControl");

            // 1. Byte-based progress via real FileSystemCleaner + batch progress across 2 items + pause freeze.
            var batchTask = vm.CleanDiskSpaceItemsAsync([byteItem, stepItem], confirm: false);
            activeTasks.Add(batchTask);
            await byteItem.MidPointReached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => byteItem.HasDeterminateProgress && byteItem.ProgressPercent >= 45,
                "byte-based cleanup reports determinate progress");
            await Layout();

            var byteRow = await GroupNavigationProbe.RealizeAsync(window, itemsControl, byteItem);
            var byteCard = byteRow.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("setting-card") && ReferenceEquals(b.DataContext, byteItem));
            var rowBar = byteCard.GetVisualDescendants().OfType<ProgressBar>().Single();
            Check(rowBar.IsVisible && !rowBar.IsIndeterminate && rowBar.Value >= 45,
                "cleanup row shows determinate ProgressBar with live percentage");
            Check(vm.IsDiskSpaceProgressVisible && !toolbarBar.IsIndeterminate && toolbarBar.Value >= 20
                && toolbarText.IsVisible && toolbarText.Text!.EndsWith('%'),
                "toolbar shows determinate batch ProgressBar and percentage text");
            Check(progressBanner.IsVisible
                && progressTitleText.Text!.Contains(byteItem.Name)
                && progressQueueBadgeText.Text == "1 / 2"
                && progressStatsText.IsVisible && progressStatsText.Text!.Length > 0
                && progressDetailText.IsVisible && progressDetailText.Text!.Contains('%'),
                "progress banner displays current item title, batch badge, live stats, and detail");
            Check(byteItem.StatusText.Contains('%') && vm.StatusMessage.Contains('%'),
                "row status pill and footer status bar both display live percentage");

            // Pause freezes determinate progress bar and shows paused percentage.
            vm.TogglePauseDiskSpaceCleanupCommand.Execute(null);
            await Layout();
            Check(rowBar.IsVisible && !rowBar.IsIndeterminate && byteItem.StatusText.Contains('%')
                && vm.IsDiskSpaceProgressVisible && !toolbarBar.IsIndeterminate,
                "paused determinate cleanup keeps progress bar frozen at percentage");
            vm.TogglePauseDiskSpaceCleanupCommand.Execute(null);
            byteItem.ContinueGate.TrySetResult();

            // 2. Step-based progress on second item (1/4 -> 2/4 -> 4/4) and batch total >= 50%.
            await stepItem.WaitStepGateAsync(2);
            await WaitUntilAsync(() => stepItem.HasDeterminateProgress && Math.Abs(stepItem.ProgressPercent - 50) < 0.5,
                "step-based cleanup reports 2/4 = 50%");
            await Layout();
            Check(stepItem.StatusText.Contains("2 / 4") && vm.DiskSpaceProgressPercent >= 74,
                "step item displays 2 / 4 and batch progress reaches ~75%");
            stepItem.ReleaseAll();
            await batchTask.WaitAsync(TimeSpan.FromSeconds(10));
            await Layout();

            Check(!byteItem.IsProgressBarVisible && !stepItem.IsProgressBarVisible
                && !byteItem.HasDeterminateProgress && byteItem.ProgressText.Length == 0
                && !vm.IsDiskSpaceProgressVisible && !vm.HasDiskSpaceProgressPercentText,
                "progress state and bars clear after completion");

            // 3. Indeterminate cleanup shows live elapsed time and hides pulsing bar on pause.
            var elapsedTask = vm.CleanDiskSpaceItemsAsync([elapsedItem], confirm: false);
            activeTasks.Add(elapsedTask);
            await elapsedItem.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => !elapsedItem.HasDeterminateProgress && elapsedItem.ProgressText.Contains("0:0"),
                "indeterminate cleanup displays live elapsed time");
            await Layout();
            Check(vm.IsDiskSpaceProgressVisible && vm.IsDiskSpaceProgressIndeterminate,
                "single indeterminate item uses indeterminate bar with elapsed text");
            vm.TogglePauseDiskSpaceCleanupCommand.Execute(null);
            await Layout();
            Check(!vm.IsDiskSpaceProgressVisible && !elapsedItem.IsProgressBarVisible,
                "pausing an indeterminate cleanup hides pulsing progress bars");
            vm.TogglePauseDiskSpaceCleanupCommand.Execute(null);
            elapsedItem.FinishGate.TrySetResult();
            await elapsedTask.WaitAsync(TimeSpan.FromSeconds(10));

            // 4. DiskCleanupTool COM callback forwards ScanProgress (Preparing) and PurgeProgress (Cleaning).
            var comSnapshots = new List<CleanupProgressSnapshot>();
            using (var comTracker = CleanupProgress.Begin(s => { lock (comSnapshots) comSnapshots.Add(s); }))
            {
                comTracker.SetPhase(CleanupPhase.Cleaning, expectedTotalBytes: 8192);
                var comFake = new ProgressCallbackFake();
                Check(DiskCleanupTool.RunHandlerInstance(comFake, IntPtr.Zero, @"C:\", "FakeProgress", purge: true, out _),
                    "COM handler progress run succeeds");
            }
            lock (comSnapshots)
            {
                Check(comSnapshots.Any(s => s.Phase == CleanupPhase.Preparing && s.ProcessedBytes == 8192),
                    "DiskCleanupTool ScanProgress reports Preparing bytes");
                Check(comSnapshots.Any(s => s.Phase == CleanupPhase.Cleaning && s.IsDeterminate && s.Percent >= 50 && s.TotalBytes == 8192),
                    "DiskCleanupTool PurgeProgress updates CleanupProgress determinately");
            }

            // 5. NuGetCache.ValidateAndMeasurePath reports live Preparing item count and measures in one pass.
            var validateDir = Path.Join(tempDir, "validate");
            Directory.CreateDirectory(validateDir);
            File.WriteAllBytes(Path.Join(validateDir, "f1.bin"), new byte[128]);
            File.WriteAllBytes(Path.Join(validateDir, "f2.bin"), new byte[256]);
            var prepSnapshots = new List<CleanupProgressSnapshot>();
            using (var prepTracker = CleanupProgress.Begin(s => { lock (prepSnapshots) prepSnapshots.Add(s); }))
            {
                prepTracker.SetPhase(CleanupPhase.Cleaning, expectedTotalBytes: 384);
                var measured = NuGetCache.ValidateAndMeasurePath(validateDir);
                Check(measured == 384, "ValidateAndMeasurePath sums bytes in the same walk");
            }
            lock (prepSnapshots)
                Check(prepSnapshots.Any(s => s.Phase == CleanupPhase.Preparing && s.DetailKey == "DiskSpacePreparingValidating" && s.FilesProcessed >= 1),
                    "ValidateAndMeasurePath emits Preparing validation progress");

            // 6. Relocation row and toolbar progress bars: indeterminate -> determinate % -> indeterminate -> cleared.
            var relocTask = vm.MoveDiskSpaceItemAsync(relocItem, drive, confirm: false);
            activeTasks.Add(relocTask);
            await relocItem.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Layout();
            var relocRow = await GroupNavigationProbe.RealizeAsync(window, itemsControl, relocItem);
            var relocCard = relocRow.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("setting-card") && ReferenceEquals(b.DataContext, relocItem));
            var relocBar = relocCard.GetVisualDescendants().OfType<ProgressBar>().Single();
            Check(relocBar.IsVisible && relocBar.IsIndeterminate
                && vm.IsDiskSpaceProgressVisible && toolbarBar.IsIndeterminate,
                "relocation starts with visible indeterminate row and toolbar progress bars");

            relocItem.SetProgress("Copying… 62%", 62);
            await Layout();
            Check(relocBar.IsVisible && !relocBar.IsIndeterminate && Math.Abs(relocBar.Value - 62) < 0.5
                && !toolbarBar.IsIndeterminate && Math.Abs(toolbarBar.Value - 62) < 0.5
                && toolbarText.IsVisible && toolbarText.Text == "62%"
                && progressBanner.IsVisible
                && progressTitleText.Text!.Contains(relocItem.Name)
                && progressTitleText.Text!.Contains(relocItem.GetTargetPath(drive))
                && progressDetailText.Text == "Copying… 62%"
                && relocItem.StatusText == "Copying… 62%" && vm.StatusMessage.Contains("62%"),
                "relocation determinate progress updates row ProgressBar, top banner title/target/detail, toolbar ProgressBar, and status text");

            relocItem.SetProgress("Cleaning up source files…", null);
            await Layout();
            Check(relocBar.IsVisible && relocBar.IsIndeterminate && toolbarBar.IsIndeterminate
                && !toolbarText.IsVisible,
                "relocation delete phase switches row and toolbar bars back to indeterminate");

            relocItem.FinishGate.TrySetResult();
            Check(await relocTask.WaitAsync(TimeSpan.FromSeconds(10)), "relocation finishes cleanly");
            await Layout();
            Check(!relocItem.IsProgressBarVisible && !relocItem.HasDeterminateProgress && relocItem.ProgressPercent == 0
                && !vm.IsDiskSpaceProgressVisible && !vm.HasDiskSpaceProgressPercentText,
                "relocation progress bars and percentage clear after completion");

            return "PASS progress: FileSystemCleaner byte progress, row & toolbar determinate ProgressBars, pause percentage freeze, step progress (2/4), indeterminate elapsed timer & pause hide, COM ScanProgress/PurgeProgress forwarding, single-pass validation Preparing progress, relocation row & toolbar progress bars, and post-clean/move reset";
        }
        finally
        {
            vm.OperationQueue.CancelCleanup();
            vm.OperationQueue.Resume();
            byteItem?.ContinueGate.TrySetResult();
            stepItem?.ReleaseAll();
            elapsedItem?.FinishGate.TrySetResult();
            relocItem?.FinishGate.TrySetResult();
            if (activeTasks.Count > 0)
            {
                try { await Task.WhenAll(activeTasks).WaitAsync(TimeSpan.FromSeconds(10)); }
                catch { /* best-effort drain before restoring groups and tempDir */ }
            }
            vm.AllDiskSpaceGroups.Clear();
            vm.AllDiskSpaceGroups.AddRange(savedAllGroups);
            vm.DiskRows.Replace(savedDisplayedGroups, restoreExpansion: false);
            vm.SearchText = savedSearch;
            vm.SelectedTabIndex = savedTab;
            vm.NotifyDiskSpaceTestSummaryRefresh();
            await restoreLists();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>
    ///     Drives the real row button and confirmation dialog for a synthetic cleanup placed in the live
    ///     list, and checks the operated row stays where it was on screen while working and afterwards.
    /// </summary>
    public static async Task<string> RunOperationScrollAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window,
        MainViewModel vm
    )
    {
        if (vm.IsDiskSpaceActive)
            throw new InvalidOperationException("Wait until the current disk operation/scan finishes.");

        vm.EnsureDiskSpaceItems();
        using var status = vm.BeginProbe();
        var restoreLists = window.CaptureProbeListState(vm);
        var savedTab = vm.SelectedTabIndex;
        var savedSearch = vm.SearchText;
        var viewer = window.FindControl<ScrollViewer>("DiskSpaceContentScrollViewer")!;
        var items = window.FindControl<ItemsControl>("DiskSpaceGroupsItemsControl")!;
        var results = new List<string>();
        var added = new List<ElapsedOnlyCleanup>();
        var activeTasks = new List<Task>();

        async Task Layout()
        {
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        }

        async Task Scenario(string scenario, double viewportFraction)
        {
            var item = new ElapsedOnlyCleanup("OperationScroll-" + scenario);
            added.Add(item);
            vm.AddDiskSpaceItem(item);
            var host = vm.AllDiskSpaceGroups.Single(g => g.Items.Contains(item));
            host.Items.Move(host.Items.Count - 1, host.Items.Count / 2);
            vm.RefreshDisplayedDiskSpaceGroups();
            await Layout();

            await GroupNavigationProbe.RealizeAsync(window, items, item);
            // The panel may hand the item a different container whenever it re-estimates.
            Control Row() => items.ContainerFromItem(item) ?? throw new InvalidOperationException($"{scenario}: operated row is no longer realized");
            double RowTop() => Row().TranslatePoint(default, window)!.Value.Y;
            double RowInViewer() => Row().TranslatePoint(default, viewer)!.Value.Y;
            viewer.Offset = new Vector(0, viewer.Offset.Y + RowInViewer()
                - (viewer.Viewport.Height - Row().Bounds.Height) * viewportFraction);
            await Layout();
            var button = Row().GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("cta-compact"));
            button.Focus(Avalonia.Input.NavigationMethod.Pointer);
            await Layout();

            string State() => $"y={RowTop():0.#}, height={Row().Bounds.Height:0.#}, offset={viewer.Offset.Y:0.#}, viewport={viewer.Viewport.Height:0.#}";
            bool Visible()
            {
                var y = RowInViewer();
                // Rows land on whole pixels while offsets do not, so allow one pixel of clipping.
                return y >= -1.5 && y + Row().Bounds.Height <= viewer.Bounds.Height + 1.5;
            }
            Check(Visible(), $"{scenario}: row positioned inside the viewport ({State()})");
            var before = RowTop();
            // Held where it was clicked, except that a growing row or the progress banner may not push it out.
            bool Held()
            {
                var top = viewer.TranslatePoint(default, window)!.Value.Y;
                var expected = Math.Max(top, Math.Min(before, top + viewer.Viewport.Height - Row().Bounds.Height));
                return Visible() && Math.Abs(RowTop() - expected) <= 1;
            }
            var trace = $"{scenario} before[{State()}]";

            var existing = desktop.Windows.ToHashSet();
            var command = vm.CleanDiskSpaceItemCommand.ExecuteAsync(item);
            activeTasks.Add(command);
            await Layout();
            var dialog = desktop.Windows.OfType<DiskSpaceCleanConfirmWindow>().Single(w => !existing.Contains(w));
            dialog.FindControl<Button>("ConfirmButton")!
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await item.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Layout();
            trace += $" working[{State()}, visible={Visible()}]";
            var working = Held();

            item.FinishGate.TrySetResult();
            await command.WaitAsync(TimeSpan.FromSeconds(10));
            // The row is released a moment after the queue drains; measure where it is left.
            await Task.Delay(MainWindow.DiskOperationPinSettleTime + TimeSpan.FromMilliseconds(200));
            await Layout();
            trace += $" done[{State()}, visible={Visible()}]";
            Check(working && Held(), trace);
            results.Add(trace);
        }

        try
        {
            vm.SearchText = "";
            vm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
            await Layout();
            await Scenario("top", 0);
            await Scenario("middle", 0.5);
            await Scenario("bottom", 1);
            return "PASS operation_scroll: " + string.Join(" | ", results);
        }
        finally
        {
            foreach (var window2 in desktop.Windows.OfType<DiskSpaceCleanConfirmWindow>().ToList())
                window2.Close(false);
            foreach (var item in added)
                item.FinishGate.TrySetResult();
            try { await Task.WhenAll(activeTasks).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch { /* best-effort drain before removing the synthetic rows */ }
            foreach (var group in vm.AllDiskSpaceGroups)
                foreach (var item in added)
                    group.Items.Remove(item);
            vm.RefreshDisplayedDiskSpaceGroups();
            vm.SearchText = savedSearch;
            vm.SelectedTabIndex = savedTab;
            vm.NotifyDiskSpaceTestSummaryRefresh();
            await restoreLists();
        }
    }

    public static async Task<string> RunExitGuardAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window,
        MainViewModel vm
    )
    {
        if (vm.IsDiskSpaceActive)
            throw new InvalidOperationException("Wait until the current disk operation/scan finishes.");

        using var status = vm.BeginProbe();
        Check(!vm.ShouldConfirmExit(out _, out _, out _, out _), "no exit confirmation when idle");

        var itemA = new SteppedCleanup("ExitA", stepCount: 2);
        var itemB = new SteppedCleanup("ExitB", stepCount: 1);
        var batchTask = vm.CleanDiskSpaceItemsAsync([itemA, itemB], confirm: false);
        try
        {
            await itemA.WaitForStepEnteredAsync(1);
            Check(vm.ShouldConfirmExit(out var runningTitle, out var runningMsg, out var stopBtn, out var stayBtn)
                && runningTitle.Length > 0 && runningMsg.Contains(itemA.Name)
                && stopBtn != stayBtn, "active cleanup requires exit confirmation");

            // 1. Trigger a real MainWindow.Close() and click "Keep cleaning" on the real modal dialog.
            var existingWindows = desktop.Windows.ToHashSet();
            window.Close();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var dialog = desktop.Windows.Single(w => !existingWindows.Contains(w) && w.DataContext is MsBoxCustomViewModel);
            try
            {
                // Duplicate close while dialog is open must not open a second dialog.
                window.Close();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var dialogs = desktop.Windows.Where(w => !existingWindows.Contains(w) && w.DataContext is MsBoxCustomViewModel).ToList();
                Check(dialogs.Count == 1, "duplicate close does not stack exit confirmation dialogs");

                var model = (MsBoxCustomViewModel)dialog.DataContext!;
                Check(model.ContentMessage.Contains(itemA.Name), "exit dialog displays active item name");
                model.ButtonClick(stayBtn);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
            finally
            {
                if (dialog.IsVisible)
                    dialog.Close();
            }

            Check(window.IsVisible && vm.OperationQueue.IsRunning && !itemA.WasCancelled,
                "choosing Keep cleaning leaves window open and cleanup running");

            // 2. Pause cleanup and verify paused wording, then confirm exit -> cancels cleanup cleanly before closing.
            vm.TogglePauseDiskSpaceCleanupCommand.Execute(null);
            Check(vm.ShouldConfirmExit(out _, out var pausedMsg, out _, out _)
                && pausedMsg.Contains('2'), "paused cleanup exit confirmation reports remaining items");

            var closeRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var promptCount = 0;
            window.ExitConfirmationOverride = (_, message, _, _) =>
            {
                promptCount++;
                Check(message == pausedMsg, "paused exit prompt receives paused message");
                return Task.FromResult(true);
            };
            window.CloseWindowOverride = () => closeRequested.TrySetResult();

            window.Close();
            await closeRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await batchTask.WaitAsync(TimeSpan.FromSeconds(10));

            Check(promptCount == 1 && !vm.OperationQueue.IsRunning && !vm.OperationQueue.IsPaused
                && vm.OperationQueue.WasCancelled && itemA.WasCancelled
                && itemB.QueuePosition == 0 && !itemB.HasEnteredStep(1),
                "confirming exit cancels paused/running cleanup cleanly before closing");

            return "PASS exit_guard: idle skips prompt, real modal dialog on Close() cancels exit & blocks duplicate prompts, Keep cleaning continues cleanup, paused exit wording, and confirming exit cleanly cancels & drains cleanup before closing";
        }
        finally
        {
            window.ExitConfirmationOverride = null;
            window.CloseWindowOverride = null;
            vm.OperationQueue.CancelCleanup();
            vm.OperationQueue.Resume();
            itemA.ReleaseStep(1);
            itemA.ReleaseStep(2);
            itemB.ReleaseStep(1);
            await batchTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private sealed class ByteProgressCleanup : DiskSpaceCleanupItem
    {
        private readonly string _name;
        private readonly string _dirA;
        private readonly string _dirB;
        public TaskCompletionSource MidPointReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override string NameKey => _name;
        public override string DescriptionKey => "TempFilesCleanupDescription";

        public ByteProgressCleanup(string name, string root)
        {
            _name = name;
            _dirA = Path.Join(root, "partA");
            _dirB = Path.Join(root, "partB");
            Directory.CreateDirectory(_dirA);
            Directory.CreateDirectory(_dirB);
            File.WriteAllBytes(Path.Join(_dirA, "one.bin"), new byte[1024]);
            File.WriteAllBytes(Path.Join(_dirB, "two.bin"), new byte[1024]);
            SizeBytes = 2048;
            State = DiskSpaceItemState.Scanned;
        }

        protected override Task<long> ScanCore(CancellationToken cancellationToken) =>
            Task.FromResult(FileSystemCleaner.GetDirectorySize(_dirA, cancellationToken)
                + FileSystemCleaner.GetDirectorySize(_dirB, cancellationToken));

        protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
        {
            FileSystemCleaner.DeleteDirectoryContents(_dirA, cancellationToken);
            // Allow throttled emit window so midpoint is guaranteed to emit even on fast disks.
            await Task.Delay(100, cancellationToken);
            CleanupProgress.ReportBytesDelta(0, 0, 0);
            MidPointReached.TrySetResult();
            await ContinueGate.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            FileSystemCleaner.DeleteDirectoryContents(_dirB, cancellationToken);
            return true;
        }
    }

    private sealed class StepProgressCleanup : DiskSpaceCleanupItem
    {
        private readonly string _name;
        private readonly int _totalSteps;
        private readonly TaskCompletionSource[] _reached;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _bytes = 400;
        public override string NameKey => _name;
        public override string DescriptionKey => "TempFilesCleanupDescription";

        public StepProgressCleanup(string name, int totalSteps)
        {
            _name = name;
            _totalSteps = totalSteps;
            _reached = Enumerable.Range(0, totalSteps)
                .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            SizeBytes = _bytes;
            State = DiskSpaceItemState.Scanned;
        }

        public Task WaitStepGateAsync(int stepOneBased) =>
            _reached[stepOneBased - 1].Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void ReleaseAll() => _release.TrySetResult();

        protected override Task<long> ScanCore(CancellationToken cancellationToken) => Task.FromResult(_bytes);

        protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
        {
            CleanupProgress.SetStepProgress(0, _totalSteps);
            for (var i = 0; i < _totalSteps; i++)
            {
                CleanupProgress.SetStepProgress(i + 1, _totalSteps);
                _reached[i].TrySetResult();
                if (i == 1)
                    await _release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            _bytes = 0;
            return true;
        }
    }

    private sealed class ElapsedOnlyCleanup : DiskSpaceCleanupItem
    {
        private readonly string _name;
        private long _bytes = 100;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override string NameKey => _name;
        public override string DescriptionKey => "TempFilesCleanupDescription";

        public ElapsedOnlyCleanup(string name)
        {
            _name = name;
            SizeBytes = _bytes;
            State = DiskSpaceItemState.Scanned;
        }

        protected override Task<long> ScanCore(CancellationToken cancellationToken) => Task.FromResult(_bytes);

        protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await FinishGate.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            _bytes = 0;
            return true;
        }
    }

    private sealed class ProgressRelocation : DiskSpaceRelocationItem
    {
        private readonly string _name;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override string NameKey => _name;
        public override string DescriptionKey => "DownloadsRelocationDescription";
        public override string DefaultLocationText => @"C:\ProbeDefault";
        public override bool IsAtDefaultLocation => true;

        public ProgressRelocation(string name, DriveOption drive)
        {
            _name = name;
            CurrentLocation = @"C:\ProbeSource";
            SizeBytes = 1024;
            State = DiskSpaceItemState.Scanned;
            SelectedTargetDrive = drive;
        }

        public void SetProgress(string text, double? percent) => ReportProgress(() => text, percent);

        public override string GetTargetPath(DriveOption drive) => Path.Join(drive.Root, "ProbeDestination");

        protected override Task RefreshCoreAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        protected override async Task<(bool Succeeded, string? Error)> MoveCoreAsync(
            DriveOption drive,
            CancellationToken cancellationToken
        )
        {
            Started.TrySetResult();
            await FinishGate.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return (true, null);
        }

        protected override Task<(bool Succeeded, string? Error)> RestoreDefaultCoreAsync(CancellationToken cancellationToken)
            => Task.FromResult<(bool, string?)>((true, null));
    }

    private sealed class ProgressCallbackFake : DiskCleanupTool.IEmptyVolumeCache2
    {
        public int Initialize(IntPtr hkRegKey, string pcwszVolume, ref IntPtr ppwszDisplayName, ref IntPtr ppwszDescription, ref uint pdwFlags) => 0;
        public int InitializeEx(IntPtr hkRegKey, string pcwszVolume, string pcwszKeyName, ref IntPtr ppwszDisplayName, ref IntPtr ppwszDescription, ref IntPtr ppwszBtnText, ref uint pdwFlags) => 0;
        public int GetSpaceUsed(out ulong pdwlSpaceUsed, DiskCleanupTool.IEmptyVolumeCacheCallBack? picb)
        {
            pdwlSpaceUsed = 8192;
            picb?.ScanProgress(8192, 0, null);
            return 0;
        }
        public int Purge(ulong dwlSpaceToFree, DiskCleanupTool.IEmptyVolumeCacheCallBack? picb)
        {
            picb?.PurgeProgress(4096, 8192, 0, null);
            Thread.Sleep(100);
            picb?.PurgeProgress(6144, 8192, 0, null);
            return 0;
        }
        public int ShowProperties(IntPtr hwnd) => 0;
        public int Deactivate(out uint pdwFlags) { pdwFlags = 0; return 0; }
    }

    private sealed class DelayedCancelCleanup : DiskSpaceCleanupItem
    {
        private readonly string _name;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishUnwind { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override string NameKey => _name;
        public override string DescriptionKey => "TempFilesCleanupDescription";
        protected override bool TracksFreedBytesDuringClean => true;

        public DelayedCancelCleanup(string name)
        {
            _name = name;
            SizeBytes = 500;
            State = DiskSpaceItemState.Scanned;
        }

        protected override Task<long> ScanCore(CancellationToken cancellationToken) => Task.FromResult(500L);

        protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            // Simulate a native handler that cannot unwind immediately upon cancellation.
            await FinishUnwind.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }
    }

    private sealed class SteppedCleanup : DiskSpaceCleanupItem
    {
        private readonly string _name;
        private readonly int _stepCount;
        private readonly string? _partialDeleteFile;
        private readonly long _remainingBytesAfterPartial;
        private readonly TaskCompletionSource[] _entered;
        private readonly TaskCompletionSource[] _gates;
        private long _bytes;

        public bool SuppressPauseInside { get; init; }
        public string WorkingText => Jeek.Avalonia.Localization.Localizer.Get("DiskSpaceCleaning");
        public override string NameKey => _name;
        public override string DescriptionKey => "TempFilesCleanupDescription";

        public SteppedCleanup(string name, int stepCount, string? partialDeleteFile = null, long remainingBytesAfterPartial = 0)
        {
            _name = name;
            _stepCount = stepCount;
            _partialDeleteFile = partialDeleteFile;
            _remainingBytesAfterPartial = remainingBytesAfterPartial;
            _bytes = partialDeleteFile is not null ? new FileInfo(partialDeleteFile).Length + remainingBytesAfterPartial : 100;
            _entered = Enumerable.Range(0, stepCount)
                .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            _gates = Enumerable.Range(0, stepCount)
                .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            SizeBytes = _bytes;
            State = DiskSpaceItemState.Scanned;
        }

        public Task WaitForStepEnteredAsync(int stepOneBased) =>
            _entered[stepOneBased - 1].Task.WaitAsync(TimeSpan.FromSeconds(10));

        public bool HasEnteredStep(int stepOneBased) => _entered[stepOneBased - 1].Task.IsCompleted;

        public void ReleaseStep(int stepOneBased) => _gates[stepOneBased - 1].TrySetResult();

        public void ReleaseAll()
        {
            foreach (var gate in _gates)
                gate.TrySetResult();
        }

        protected override Task<long> ScanCore(CancellationToken cancellationToken) => Task.FromResult(_bytes);

        protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
        {
            using var _ = SuppressPauseInside ? PauseGate.Suppress() : null;
            for (var i = 0; i < _stepCount; i++)
            {
                await PauseGate.WaitCurrentIfPausedAsync(cancellationToken);
                _entered[i].TrySetResult();
                await _gates[i].Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                if (i == 0 && _partialDeleteFile is not null)
                {
                    FileSystemCleaner.DeleteFile(_partialDeleteFile);
                    _bytes = _remainingBytesAfterPartial;
                }
            }
            _bytes = 0;
            return true;
        }
    }

    private static void Check(bool condition, string message) => DiskSpaceCleanupProbe.Require(condition, message);

    private sealed class Cleanup : DiskSpaceCleanupItem
    {
        private readonly string _name;
        private readonly List<string> _trace;
        private readonly Task _gate;
        private long _bytes = 100;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override string NameKey => _name;
        public override string DescriptionKey => "TempFilesCleanupDescription";

        // The fixtures start scanned, without writing any files.
        public Cleanup(string name, List<string> trace, Task gate)
        {
            _name = name;
            _trace = trace;
            _gate = gate;
            SizeBytes = 100;
            State = DiskSpaceItemState.Scanned;
        }

        protected override Task<long> ScanCore(CancellationToken cancellationToken) => Task.FromResult(_bytes);
        protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
        {
            _trace.Add(_name);
            Started.TrySetResult();
            await _gate.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            _bytes = 0;
            return true;
        }
    }

    private sealed class Move : DiskSpaceRelocationItem
    {
        private readonly string _name;
        private readonly List<string> _trace;
        public bool RejectCheck { get; init; }
        public long ScanBytes { get; init; } = 1;
        public string? RefreshSource { get; init; }
        public string? ExecutedDrive { get; private set; }
        public bool Restored { get; private set; }
        public override string NameKey => _name;
        public override string DescriptionKey => "DownloadsRelocationDescription";
        public override string DefaultLocationText => @"C:\ProbeDefault";
        public override bool IsAtDefaultLocation => Restored;

        public Move(string name, List<string> trace, DriveOption drive)
        {
            _name = name;
            _trace = trace;
            CurrentLocation = @"C:\ProbeSource";
            SizeBytes = 1;
            State = DiskSpaceItemState.Scanned;
            SelectedTargetDrive = drive;
        }

        protected override Task RefreshCoreAsync(CancellationToken cancellationToken)
        {
            SizeBytes = ScanBytes;
            if (RefreshSource is not null)
                CurrentLocation = RefreshSource;
            return Task.CompletedTask;
        }

        public override string GetTargetPath(DriveOption drive) => Path.Join(drive.Root, "ProbeDestination");
        public override Task<(bool Succeeded, string? Error)> CheckAsync(DriveOption drive,
            CancellationToken cancellationToken = default)
        {
            _trace.Add(_name);
            return Task.FromResult<(bool, string?)>((!RejectCheck, RejectCheck ? "Injected target unavailable" : null));
        }
        protected override Task<(bool Succeeded, string? Error)> MoveCoreAsync(DriveOption drive, CancellationToken cancellationToken)
        {
            ExecutedDrive = drive.Root;
            return Task.FromResult<(bool, string?)>((true, null));
        }
        protected override Task<(bool Succeeded, string? Error)> RestoreDefaultCoreAsync(CancellationToken cancellationToken)
        {
            _trace.Add(_name);
            Restored = true;
            return Task.FromResult<(bool, string?)>((true, null));
        }
    }
}
