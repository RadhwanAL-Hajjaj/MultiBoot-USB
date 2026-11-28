using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using MultiBoot.Core;
using MultiBoot.Core.Boot;
using MultiBoot.Core.Disk;
using MultiBoot.Core.Iso;
using MultiBoot.Core.WinSetup;

namespace MultiBoot.App;

public sealed class IsoItem : System.ComponentModel.INotifyPropertyChanged
{
    private UnattendOptions _unattend = new();
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public UnattendOptions Unattend
    {
        get => _unattend;
        set { _unattend = value; PropertyChanged?.Invoke(this, new(nameof(Unattend))); PropertyChanged?.Invoke(this, new(nameof(WindowsOptions))); }
    }
    public string WindowsOptions => Info.Family != OsFamily.Windows ? "" : Unattend.IsEmpty ? "(none)" : AutounattendGenerator.Describe(Unattend);
    public required string FullPath { get; init; }
    public required IsoInfo Info { get; init; }
    public string FileName => Path.GetFileName(FullPath);
    public string Detected => Info.DisplayName;
    public string Label => Info.VolumeId;
    public string Size => DiskInfo.FormatSize(new FileInfo(FullPath).Length);
    public string Folder => Info.Family switch
    {
        OsFamily.Windows => "Windows",
        OsFamily.Linux => "Linux",
        _ => "Utilities",
    };
    public string RelativePath => $"{Folder}/{FileName}";
}

public partial class MainWindow : Window
{
    private readonly ObservableCollection<IsoItem> _isos = [];

    public MainWindow()
    {
        InitializeComponent();
        IsoList.ItemsSource = _isos;
        Loaded += async (_, _) =>
        {
            LoadBundle();
            RefreshDrives();
            // "Open with" / command line: MultiBoot.exe a.iso b.iso → preload them into the queue
            var files = Environment.GetCommandLineArgs().Skip(1).Where(File.Exists).ToList();
            if (files.Count > 0) await AddFilesAsync(files);
        };
    }

    private void Log(string line) => Dispatcher.Invoke(() =>
    {
        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}\n");
        LogBox.ScrollToEnd();
    });

    private void SetStatus(string s) => Dispatcher.Invoke(() => StatusText.Text = s);

    // ---- drives ----

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshDrives();

    private void RefreshDrives()
    {
        try
        {
            var all = DiskEnumerator.EnumerateAll();
            foreach (var d in all.Where(d => !d.Verdict.Allowed))
                Log($"Hidden disk {d.Disk.Number} ({d.Disk.Vendor} {d.Disk.Product}, {d.Disk.BusType}): {d.Verdict.Reason}");
            var eligible = all.Where(d => d.Verdict.Allowed).Select(d => d.Disk).ToList();
            DriveCombo.ItemsSource = eligible;
            DriveCombo.SelectedIndex = eligible.Count > 0 ? 0 : -1;
            SetStatus(eligible.Count == 0 ? "No eligible USB drives found. Internal disks are never listed." : $"{eligible.Count} USB drive(s) found.");
        }
        catch (Exception ex)
        {
            Log("Drive enumeration failed: " + ex.Message);
        }
    }

    private void DriveCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (DriveCombo.SelectedItem is not DiskInfo d) { DriveDetails.Text = ""; return; }
        string Basic(string boot) =>
            $"{d.DevicePath} · bus {d.BusType} · {(d.RemovableMedia ? "removable" : "fixed USB")} · rev {d.Revision} · serial {d.Serial} · " +
            $"{d.BytesPerSector}-byte sectors · {d.PartitionCount} partition(s) · bootloader: {boot}";
        DriveDetails.Text = Basic("checking…");
        _ = Task.Run(() => UsbBuilder.Detect(d)).ContinueWith(t =>
        {
            if (!ReferenceEquals(DriveCombo.SelectedItem, d)) return; // selection moved on
            var info = t.IsCompletedSuccessfully ? t.Result : null;
            DriveDetails.Text = Basic(info is null ? "none (not a MultiBoot drive)"
                : info.Stamp is { } s ? $"MultiBoot {s.BundleVersion} ({info.Scheme}, installed {s.Installed:yyyy-MM-dd})"
                : $"MultiBoot layout ({info.Scheme}), version unknown");
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // ---- create / update ----

    private BootBundle? LoadBundle()
    {
        try
        {
            var b = BootBundle.Load(BootBundle.DefaultDirectory);
            BundleText.Text = b.Describe();
            return b;
        }
        catch (Exception ex)
        {
            BundleText.Text = "Boot files missing: " + ex.Message;
            Log(BundleText.Text);
            return null;
        }
    }

    private BuildOptions ReadOptions() => new()
    {
        Scheme = SchemeCombo.SelectedIndex == 0 ? TargetScheme.Gpt : TargetScheme.Mbr,
        FileSystem = FsCombo.SelectedIndex == 0 ? DataFileSystem.ExFat : DataFileSystem.Ntfs,
        EspMiB = EspCombo.SelectedIndex == 0 ? 32 : 64,
        ClusterSize = int.Parse((string)((System.Windows.Controls.ComboBoxItem)ClusterCombo.SelectedItem).Tag),
        Menu = new GrubMenuOptions { TimeoutSeconds = int.TryParse(TimeoutBox.Text, out var t) ? t : 10 },
        VerifyCopies = VerifyCheck.IsChecked == true,
        DryRun = DryRunCheck.IsChecked == true,
    };

    private bool ConfirmDestroy(DiskInfo disk) =>
        MessageBox.Show(this,
            $"ALL DATA on this drive will be destroyed:\n\n{disk.DisplayName}\n{disk.DevicePath}\n\nContinue?",
            "Confirm destructive write", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async Task RunBusy(string status, Func<Task> work, bool refreshAfter)
    {
        CreateButton.IsEnabled = UpdateButton.IsEnabled = false;
        try
        {
            SetStatus(status);
            Progress.Value = 0;
            await work();
        }
        catch (Exception ex)
        {
            Log("ERROR: " + ex.Message);
            SetStatus("Failed: " + ex.Message);
        }
        finally
        {
            CreateButton.IsEnabled = UpdateButton.IsEnabled = true;
            if (refreshAfter) RefreshDrives();
        }
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        if (DriveCombo.SelectedItem is not DiskInfo disk) { SetStatus("Select a USB drive first."); return; }
        var bundle = LoadBundle();
        if (bundle is null) { SetStatus("Boot files missing — see log."); return; }
        var o = ReadOptions();
        if (!o.DryRun && !ConfirmDestroy(disk)) return;
        var isos = _isos.Select(i => i.FullPath).ToList();
        o = o with { Unattend = _isos.Where(i => !i.Unattend.IsEmpty).ToDictionary(i => i.FullPath, i => i.Unattend, StringComparer.OrdinalIgnoreCase) };
        var progress = new Progress<double>(p => Progress.Value = p);

        await RunBusy(o.DryRun ? "Planning (dry run)…" : "Creating USB…", async () =>
        {
            await Task.Run(() => UsbBuilder.CreateAsync(disk, o, bundle, isos, Log, progress));
            SetStatus(o.DryRun ? "Dry run complete — nothing written." : "USB drive created.");
        }, refreshAfter: !o.DryRun);
    }

    private async void UpdateBootloader_Click(object sender, RoutedEventArgs e)
    {
        if (DriveCombo.SelectedItem is not DiskInfo disk) { SetStatus("Select a USB drive first."); return; }
        var bundle = LoadBundle();
        if (bundle is null) { SetStatus("Boot files missing — see log."); return; }
        var o = ReadOptions();
        if (!o.DryRun && MessageBox.Show(this, $"Rewrite the boot partition of\n\n{disk.DisplayName}\n\nISOs on the data partition are kept.",
                "Update bootloader", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;

        await RunBusy("Updating bootloader…", async () =>
        {
            await Task.Run(() => UsbBuilder.UpdateBootloader(disk, bundle, o.Menu, o.DryRun, Log));
            SetStatus(o.DryRun ? "Dry run complete — nothing written." : "Bootloader updated.");
        }, refreshAfter: !o.DryRun);
    }

    // ---- ISO queue ----

    private void IsoList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void IsoList_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) _ = AddFilesAsync(files);
    }

    private void AddIsos_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Disk images (*.iso;*.img;*.wim;*.vhd;*.vhdx)|*.iso;*.img;*.wim;*.vhd;*.vhdx|All files|*.*", Multiselect = true };
        if (dlg.ShowDialog(this) == true) _ = AddFilesAsync(dlg.FileNames);
    }

    private async Task AddFilesAsync(IEnumerable<string> files)
    {
        foreach (var f in files.Where(File.Exists))
        {
            if (_isos.Any(i => string.Equals(i.FullPath, f, StringComparison.OrdinalIgnoreCase))) continue;
            try
            {
                var info = await Task.Run(() => IsoInspector.Inspect(f));
                _isos.Add(new IsoItem { FullPath = f, Info = info });
                Log($"{Path.GetFileName(f)} → {info.DisplayName} [label '{info.VolumeId}', ISO9660={info.HasIso9660}, UDF={info.HasUdf}]");
            }
            catch (Exception ex)
            {
                Log($"{Path.GetFileName(f)}: could not inspect — {ex.Message}");
            }
        }
    }

    private void WindowsOptions_Click(object sender, RoutedEventArgs e)
    {
        if (IsoList.SelectedItem is not IsoItem item) { SetStatus("Select a Windows ISO first."); return; }
        if (item.Info.Family != OsFamily.Windows) { SetStatus($"{item.FileName} is not a Windows ISO."); return; }
        var dlg = new WindowsOptionsDialog(item.FileName, item.Unattend) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            item.Unattend = dlg.Result;
            Log($"{item.FileName}: Windows options = {item.WindowsOptions}");
        }
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in IsoList.SelectedItems.Cast<IsoItem>().ToList()) _isos.Remove(item);
    }

    // ---- Help menu ----

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.F1) { Help_Click(sender, e); e.Handled = true; }
    }

    private void Help_Click(object sender, RoutedEventArgs e) =>
        AboutDialog.Open("https://github.com/RadhwanAL-Hajjaj/MultiBoot-USB#readme");

    private void ReportProblem_Click(object sender, RoutedEventArgs e) =>
        AboutDialog.Open("https://github.com/RadhwanAL-Hajjaj/MultiBoot-USB/issues");

    private void About_Click(object sender, RoutedEventArgs e) =>
        new AboutDialog { Owner = this }.ShowDialog();

    private void ExportGrub_Click(object sender, RoutedEventArgs e)
    {
        if (_isos.Count == 0) { SetStatus("Add some ISOs first."); return; }
        var dlg = new SaveFileDialog { FileName = "grub.cfg", Filter = "GRUB config|grub.cfg|All files|*.*" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var entries = _isos.Select(i => new BootEntry { RelativePath = i.RelativePath, Info = i.Info }).ToList();
            File.WriteAllText(dlg.FileName, GrubConfigGenerator.Generate(entries));
            Log($"Wrote {dlg.FileName}");
        }
        catch (Exception ex)
        {
            Log("grub.cfg generation failed: " + ex.Message);
        }
    }
}
