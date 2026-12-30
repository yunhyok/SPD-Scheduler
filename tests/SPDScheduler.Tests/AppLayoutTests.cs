using System.Drawing;
using System.Windows.Forms;
using SPDScheduler.App;
using SPDScheduler.Core;

namespace SPDScheduler.Tests;

internal static class AppLayoutTests
{
    public static IEnumerable<(string, Func<Task>)> All()
    {
        yield return ("Long monitoring errors keep controls visible at simulated layout scales", MainWindowLayoutAsync);
        yield return ("Thread context menu persists per-job choices and protects active jobs", () => OnSta(CheckThreadMenu));
        yield return ("Context menu and toolbar track selection state and reorder queued jobs", () => OnSta(CheckSelectionAndReorderMenu));
        yield return ("Visible empty grid handles adding first files without null-tag selection errors", () => OnSta(CheckVisibleEmptyGridAdd));
        yield return ("Picker result and tray exit survive an unresponsive process check", () => OnSta(() => CheckStalledProbe("picker")));
        yield return ("Explorer drop and tray exit survive an unresponsive process check", () => OnSta(() => CheckStalledProbe("drop")));
        yield return ("Tray exit interrupts an unresponsive check without a pending edit", () => OnSta(() => CheckStalledProbe("exit")));
        yield return ("Explorer shell items and file lists drop onto the queue before and after tray restore", () => OnSta(CheckExplorerDrops));
        yield return ("Native file drops preserve paths longer than MAX_PATH", () => OnSta(FileDropTests.CheckLongPaths));
        yield return ("Settings dialog keeps controls visible at simulated layout scales", () => OnSta(CheckSettingsDialogLayout));
        yield return ("A SAVED marker refreshes the row from saving to waiting for exit", () => OnSta(CheckSaveProgress));
    }

    private static Task MainWindowLayoutAsync() => OnSta(CheckMainWindowLayout);

    private static Task OnSta(Action check)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try { check(); result.SetResult(); }
            catch (Exception exception) { result.SetException(exception); }
        }) { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        return result.Task;
    }

    private static void CheckSaveProgress()
    {
        using var rig = new TestRig();
        rig.InitializeAsync().GetAwaiter().GetResult();
        var job = rig.Add("saved.spd");
        job.Status = JobStatus.Saving;
        job.Run = new RunRecord();
        using var form = new MainForm(rig.Engine, false, action => { action(); return Task.CompletedTask; },
            () => Task.CompletedTask, rig.DirectoryPath);
        var grid = Descendants(form).OfType<DataGridView>().Single();
        form.RefreshQueue();
        Check.Equal("저장 중", (string)grid.Rows[0].Cells[1].Value!, "Intent alone must not claim save success");
        job.Run.SaveConfirmedAt = rig.Clock.Now;
        form.RefreshQueue();
        Check.Equal("종료 대기", (string)grid.Rows[0].Cells[1].Value!, "The row must update without a JobStatus change");
    }

    private static void CheckThreadMenu()
    {
        using var rig = new TestRig();
        rig.InitializeAsync().GetAwaiter().GetResult();
        var first = rig.Add("large.spd");
        var second = rig.Add("small.spd");
        using var form = new MainForm(rig.Engine, false, action => { action(); return Task.CompletedTask; },
            () => Task.CompletedTask, rig.DirectoryPath);
        var grid = Descendants(form).OfType<DataGridView>().Single();
        var menu = grid.ContextMenuStrip!;
        var resources = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "리소스 사용 (스레드)");
        var choices = resources.DropDownItems.Cast<ToolStripMenuItem>().ToArray();
        void OpenMenu() => typeof(ToolStripDropDown).GetMethod("OnOpening",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(menu, [new System.ComponentModel.CancelEventArgs()]);
        Check.That(choices.Select(item => (int)item.Tag!).SequenceEqual([16, 24, 32, 48, 64]), "Offer all five requested thread counts");
        grid.ClearSelection();
        grid.Rows[0].Selected = true;
        OpenMenu();
        Check.That(resources.Enabled && choices.Single(item => item.Checked).Tag is 64, "New job defaults to 64 threads");
        choices.Single(item => item.Tag is 16).PerformClick();
        form.RefreshQueue();
        Check.Equal(16, first.ThreadCount, "Menu applies choice to the selected job");
        Check.Equal(64, second.ThreadCount, "Other job keeps its choice");
        Check.Equal(16, (int)grid.Rows[0].Cells["Threads"].Value!, "Column refreshes after the choice changes");
        Check.Equal(16, rig.Store.Load().Jobs.Single(job => job.Id == first.Id).ThreadCount, "Menu choice is persisted");
        grid.Rows[1].Selected = true;
        OpenMenu();
        Check.That(resources.Enabled && choices.All(item => !item.Checked), "Mixed choices have no misleading checkmark");
        choices.Single(item => item.Tag is 32).PerformClick();
        Check.That(rig.Engine.Jobs.All(job => job.ThreadCount == 32), "Multiple queued jobs can change together");
        OpenMenu();
        Check.That(choices.Single(item => item.Checked).Tag is 32, "Common choice is checked");
        form.RefreshQueue(checkPending: true);
        OpenMenu();
        Check.That(!resources.Enabled, "Do not queue resource edits behind an in-flight launch check");
        form.RefreshQueue();
        OpenMenu();
        Check.That(resources.Enabled, "Allow edits again after the check finishes");
        foreach (JobStatus status in Enum.GetValues<JobStatus>().Where(status => status != JobStatus.Queued))
        {
            first.Status = status;
            OpenMenu();
            Check.That(!resources.Enabled, "Mixed selection with a nonqueued job is protected: " + status);
        }
        grid.ClearSelection();
        OpenMenu();
        Check.That(!resources.Enabled && choices.All(item => !item.Checked), "Empty selection cannot change resources");
    }

    private static void CheckMainWindowLayout()
    {
        using var rig = new TestRig();
        rig.InitializeAsync().GetAwaiter().GetResult();
        for (int index = 0; index < 20; index++)
            rig.Engine.Document.Jobs.Add(new JobItem { FilePath = Path.Combine(rig.DirectoryPath, $"Layout fixture {index + 1}.spd") });
        string error = "프로세스에 접근할 수 없습니다. " + new string('X', 2_048);
        rig.Probe.BeforeCaptureAsync = _ => Task.FromException(new UnauthorizedAccessException(error));
        rig.TickAsync().GetAwaiter().GetResult();

        foreach (float scale in new[] { 1F, 1.5F, 2F })
        {
            using var form = new MainForm(rig.Engine, false, _ => Task.CompletedTask, () => Task.CompletedTask, rig.DirectoryPath);
            form.Scale(new SizeF(scale, scale));
            form.RefreshQueue(rig.Clock.Now.AddMinutes(1));
            var controls = Descendants(form).ToArray();
            var status = controls.OfType<Label>().Single(label => label.Text.Contains(error));
            var grid = controls.OfType<DataGridView>().Single();
            _ = form.Handle;
            foreach (Control control in controls) _ = control.Handle;
            var buttons = controls.OfType<Button>().ToArray();
            var add = buttons.Single(button => button.Text == "파일 추가");
            var monitoring = buttons.Single(button => button.Text == "감시 상세");
            var toolbar = (FlowLayoutPanel)add.Parent!;
            Check.Equal(10, buttons.Length, "Main window should retain all action buttons");
            Check.Equal(5, grid.Columns.Count, "Main window should retain all queue columns including per-job threads");
            Check.Equal("연동 안내", controls.OfType<LinkLabel>().Single().Text, "Main window should retain its help link");
            Check.That(status.AutoEllipsis && !status.AutoSize, "Long status must fit in its own cell");
            Size initial = form.Size;
            Size wide = new(initial.Width + (int)(200 * scale), initial.Height);
            foreach (Size size in new[] { initial, form.MinimumSize, wide, form.MinimumSize })
            {
                form.Size = size;
                form.PerformLayout();
                Rectangle client = form.ClientRectangle;
                foreach (Control control in buttons.Cast<Control>().Concat(controls.OfType<Label>()).Append(grid))
                {
                    Rectangle bounds = control.Bounds;
                    for (Control parent = control.Parent!; parent != form; parent = parent.Parent!)
                        bounds.Offset(parent.Location);
                    Check.That(bounds.Width > 0 && bounds.Height > 0 && client.Contains(bounds) &&
                        control.Parent!.ClientRectangle.Contains(control.Bounds),
                        $"{scale:P0} scale at {size}: {control.GetType().Name} ({control.Text[..Math.Min(control.Text.Length, 32)]}) bounds {bounds} outside {client}, parent bounds {control.Parent!.Bounds}, child bounds {control.Bounds}");
                }
                int columnsWidth = grid.Columns.Cast<DataGridViewColumn>().Sum(column => column.Width);
                Check.That(columnsWidth <= grid.ClientSize.Width,
                    $"{scale:P0} scale at {size}: grid columns need {columnsWidth}px, grid is {grid.ClientSize.Width}px wide");
                Check.That(grid.Height >= grid.ColumnHeadersHeight + 3 * grid.RowTemplate.Height,
                    $"{scale:P0} scale at {size}: queue is {grid.Height}px tall with {grid.ColumnHeadersHeight}px headers and {grid.RowTemplate.Height}px rows");
                // Windows can limit the requested form width to the desktop's maximum window size.
                int availableWidth = toolbar.ClientSize.Width - toolbar.Padding.Horizontal;
                int requiredWidth = toolbar.Controls.Cast<Control>().Sum(button => button.Width + button.Margin.Horizontal);
                Check.Equal(requiredWidth <= availableWidth, add.Top == monitoring.Top,
                    $"{scale:P0} scale at {form.Size}: toolbar needs {requiredWidth}px for one row and has {availableWidth}px");
                Check.That(grid.RowTemplate.Height > grid.Font.Height && grid.ColumnHeadersHeight > grid.Font.Height,
                    "Both row text and header text need vertical clearance");
            }
        }
    }

    private static void CheckSelectionAndReorderMenu()
    {
        using var rig = new TestRig();
        rig.InitializeAsync().GetAwaiter().GetResult();
        var first = rig.Add("alpha.spd");
        var second = rig.Add("beta.spd");
        using var form = new MainForm(rig.Engine, false, action => { action(); return Task.CompletedTask; },
            () => Task.CompletedTask, rig.DirectoryPath);
        var grid = Descendants(form).OfType<DataGridView>().Single();
        var menu = grid.ContextMenuStrip!;
        var moveUp = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text!.StartsWith("순서 위로"));
        var moveDown = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text!.StartsWith("순서 아래로"));
        var retry = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "다시 대기");
        var schedule = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text!.StartsWith("예약 변경"));
        var buttons = Descendants(form).OfType<Button>().ToArray();
        var removeBtn = buttons.Single(button => button.Text == "제거");
        var clearCompletedBtn = buttons.Single(button => button.Text == "완료 정리");
        void OpenMenu() => typeof(ToolStripDropDown).GetMethod("OnOpening",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(menu, [new System.ComponentModel.CancelEventArgs()]);

        grid.ClearSelection();
        form.RefreshQueue();
        OpenMenu();
        Check.That(!removeBtn.Enabled && !clearCompletedBtn.Enabled && !schedule.Enabled && !retry.Enabled && !moveUp.Enabled && !moveDown.Enabled,
            "Empty selection disables row-scoped actions");

        grid.Rows[1].Selected = true;
        OpenMenu();
        Check.That(removeBtn.Enabled && schedule.Enabled && !retry.Enabled && moveUp.Enabled && !moveDown.Enabled,
            "Second queued row enables move-up and schedule, disables move-down and retry");
        moveUp.PerformClick();
        form.RefreshQueue();
        Check.Equal(second.Id, rig.Engine.Jobs[0].Id, "Move-up menu item moves the selected queued job to the top");

        first.Status = JobStatus.Completed;
        form.RefreshQueue();
        Check.That(clearCompletedBtn.Enabled, "Completed jobs enable the clear-completed button");
    }

    private static void CheckVisibleEmptyGridAdd()
    {
        using var rig = new TestRig();
        rig.InitializeAsync().GetAwaiter().GetResult();
        using var form = new MainForm(rig.Engine, false, action => { action(); return Task.CompletedTask; },
            () => Task.CompletedTask, rig.DirectoryPath);
        form.ShowInTaskbar = false;
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-32000, -32000);
        form.Show();
        form.Size = form.MinimumSize;
        try
        {
            var grid = Descendants(form).OfType<DataGridView>().Single();
            Check.Equal(0, grid.Rows.Count, "Starts empty while visible");
            var first = rig.Add("first-drop.spd");
            form.RefreshQueue();
            Check.Equal(1, grid.Rows.Count, "Adding first file to a visible empty grid must not fail on SelectionChanged");
            Check.That(grid.Rows[0].Displayed && grid.Rows[0].Height > grid.Font.Height &&
                grid.ColumnHeadersHeight > grid.Font.Height && grid.Height >= grid.ColumnHeadersHeight + 3 * grid.RowTemplate.Height,
                $"First job must be readable at {grid.DeviceDpi} DPI in the smallest window ({grid.Height}px grid, {grid.Font.Height}px font)");
            Check.Equal(first.Id, (Guid)grid.Rows[0].Tag!, "Row tag is populated");
            var second = rig.Add("second-drop.spd");
            form.RefreshQueue();
            Check.Equal(2, grid.Rows.Count, "Adding subsequent files succeeds");
            grid.ClearSelection();
            grid.Rows[1].Selected = true;
            rig.Engine.Remove(first.Id);
            form.RefreshQueue();
            Check.Equal(1, grid.Rows.Count, "Removing row updates visible grid cleanly");
            Check.Equal(second.Id, (Guid)grid.Rows[0].Tag!, "Remaining row preserves its tag");
        }
        finally
        {
            form.CloseForExit();
        }
    }

    private static void CheckStalledProbe(string action)
    {
        using var rig = new TestRig();
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Probe.BeforeCaptureAsync = _ =>
        {
            entered.TrySetResult();
            if (action == "exit") release.Task.Wait(TimeSpan.FromSeconds(10));
            return release.Task;
        };
        using var context = new SchedulerContext(rig.Store, true, false, signal, rig.Probe);
        const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var form = (MainForm)typeof(SchedulerContext).GetField("window", fields)!.GetValue(context)!;
        var tray = (NotifyIcon)typeof(SchedulerContext).GetField("tray", fields)!.GetValue(context)!;
        form.ShowInTaskbar = false;
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-32000, -32000);
        var grid = Descendants(form).OfType<DataGridView>().Single();
        var checkNow = Descendants(form).OfType<Button>().Single(button => button.Text == "지금 확인");
        bool timedOut = false;
        using var watchdog = new System.Windows.Forms.Timer { Interval = 12000 };
        watchdog.Tick += (_, _) => { timedOut = true; context.ExitThread(); };
        watchdog.Start();
        Task? exercise = null;
        form.BeginInvoke(() => exercise = ExerciseAsync());
        Application.Run(context);
        release.TrySetResult();
        if (exercise?.IsFaulted == true) exercise.GetAwaiter().GetResult();
        Check.That(!timedOut && exercise?.IsCompletedSuccessfully == true && form.IsDisposed && !tray.Visible,
            "Tray exit must finish before the stalled check and remove the tray icon");
        Check.Equal(action == "exit" ? 0 : 42, rig.Store.Load().Jobs.Count, "Keep the committed queue after exit");

        async Task ExerciseAsync()
        {
            while (!checkNow.Enabled) await Task.Delay(10);
            form.Reveal();
            checkNow.PerformClick();
            await entered.Task;
            watchdog.Interval = 3000;
            var exit = tray.ContextMenuStrip!.Items.Cast<ToolStripItem>().Single(item => item.Text == "종료");
            if (action == "exit") { exit.PerformClick(); return; }
            string path = rig.CreateFile("첫 번째 파일.SPD");
            if (action == "drop")
            {
                var data = FileDropTests.ShellOnly(path);
                var e = new DragEventArgs(data, 1, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
                ((IDropTarget)grid).OnDragDrop(e);
                Check.Equal(DragDropEffects.Copy, e.Effect, "Accept the shell drop");
            }
            else await form.AddPathsAsync([path]);
            while (grid.Rows.Count == 0) await Task.Delay(10);
            Check.That(grid.Rows[0].Displayed && grid.Rows[0].Selected, "Show and select the first row automatically");
            Check.Equal(path, rig.Store.Load().Jobs.Single().FilePath, "Persist the first row before shutdown");
            watchdog.Interval = 12000;
            var batch = Enumerable.Range(0, 40).Select(i => rig.CreateFile($"row {i}.spd")).ToArray();
            await form.AddPathsAsync(batch);
            await form.AddPathsAsync([rig.CreateFile("마지막.spd")]);
            Check.That(grid.Rows[41].Displayed && grid.Rows[41].Selected && grid.SelectedRows.Count == 1,
                "Bring new files into view even after restoring a long queue");
            exit.PerformClick();
        }
    }

    private static void CheckExplorerDrops()
    {
        using var rig = new TestRig();
        rig.InitializeAsync().GetAwaiter().GetResult();
        using var form = new MainForm(rig.Engine, true, action => { action(); return Task.CompletedTask; },
            () => Task.CompletedTask, rig.DirectoryPath);
        form.ShowInTaskbar = false;
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-32000, -32000);
        _ = form.Handle;
        form.Reveal();
        var grid = Descendants(form).OfType<DataGridView>().Single();
        string first = rig.CreateFile("한글 파일.SPD");
        string second = rig.CreateFile("two.spd");
        string third = rig.CreateFile("three.spd");
        var shell = FileDropTests.ShellOnly(first);
        var files = new DataObject(DataFormats.FileDrop, new[] { second, third });
        Check.That(!shell.GetDataPresent(DataFormats.FileDrop), "Fixture must only offer shell IDs");
        Check.That(grid.AllowDrop && form.AllowDrop, "Both windows must register for drops");

        void Drop(IDropTarget target, IDataObject data, DragDropEffects allowed, DragDropEffects expected)
        {
            var e = new DragEventArgs(data, 1, 0, 0, allowed, DragDropEffects.None);
            target.OnDragEnter(e);
            Check.Equal(expected, e.Effect, "DragEnter effect");
            e.Effect = DragDropEffects.None;
            target.OnDragOver(e);
            Check.Equal(expected, e.Effect, "DragOver effect");
            target.OnDragDrop(e);
            Check.Equal(expected, e.Effect, "Drop effect");
            Application.DoEvents();
            form.RefreshQueue();
        }

        Drop(grid, new DataObject(DataFormats.Text, first), DragDropEffects.Copy, DragDropEffects.None);
        Drop(form, files, DragDropEffects.Move, DragDropEffects.None);
        Check.Equal(0, rig.Engine.Jobs.Count, "Text and move-only sources must not add jobs");
        Drop(grid, shell, DragDropEffects.Copy | DragDropEffects.Move, DragDropEffects.Copy);
        Check.Equal(1, grid.Rows.Count, "A shell-only drop adds the first row");
        form.Hide();
        form.Reveal();
        Drop(form, files, DragDropEffects.Link, DragDropEffects.Link);
        Check.That(rig.Store.Load().Jobs.Select(j => j.FileName).SequenceEqual(
            ["한글 파일.SPD", "two.spd", "three.spd"], StringComparer.OrdinalIgnoreCase), "Persist all files in drop order");
        Check.That(rig.Engine.Jobs.All(j => File.Exists(j.FilePath)), "Original files remain in place");
        form.CloseForExit();
    }

    private static void CheckSettingsDialogLayout()
    {
        using var rig = new TestRig();
        foreach (float scale in new[] { 1F, 1.5F, 2F })
        {
            using var form = new SettingsForm(new AppSettings(), rig.DirectoryPath);
            form.Scale(new SizeF(scale, scale));
            _ = form.Handle;
            var controls = Descendants(form).ToArray();
            foreach (Control control in controls) _ = control.Handle;
            var grid = controls.OfType<DataGridView>().Single();
            var sizes = scale == 2F
                ? new[] { form.Size, new Size(Math.Min(form.Width, form.LogicalToDeviceUnits(1024)), Math.Min(form.Height, form.LogicalToDeviceUnits(768))) }
                : new[] { form.Size, form.MinimumSize };
            foreach (Size size in sizes)
            {
                if (size.Width < form.MinimumSize.Width || size.Height < form.MinimumSize.Height)
                    form.MinimumSize = Size.Empty;
                form.Size = size;
                form.PerformLayout();
                Rectangle client = form.ClientRectangle;
                Check.That(grid.Height >= grid.ColumnHeadersHeight + 2 * grid.RowTemplate.Height,
                    $"SettingsForm {scale:P0} scale at {size}: rules grid should remain usable ({grid.Height}px)");
                foreach (Control control in controls.OfType<Button>().Cast<Control>().Concat(controls.OfType<Label>()).Append(grid))
                {
                    Rectangle bounds = control.Bounds;
                    for (Control parent = control.Parent!; parent != form; parent = parent.Parent!)
                        bounds.Offset(parent.Location);
                    Check.That(bounds.Width > 0 && bounds.Height > 0 && client.Contains(bounds) &&
                        control.Parent!.ClientRectangle.Contains(control.Bounds),
                        $"SettingsForm {scale:P0} scale at {size}: {control.GetType().Name} ({control.Text[..Math.Min(control.Text.Length, 24)]}) bounds {bounds} outside {client}");
                }
            }
        }
    }

    private static IEnumerable<Control> Descendants(Control parent) =>
        parent.Controls.Cast<Control>().SelectMany(control => Descendants(control).Prepend(control));
}
