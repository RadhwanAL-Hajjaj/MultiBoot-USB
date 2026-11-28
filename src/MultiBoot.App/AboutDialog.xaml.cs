using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Documents;
using MultiBoot.Core.Boot;

namespace MultiBoot.App;

public partial class AboutDialog : Window
{
    public static string AppVersion
    {
        get
        {
            var info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            // strip the "+<git sha>" build-metadata suffix
            string v = info is { Length: > 0 } ? info.Split('+')[0] : Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0";
            return v;
        }
    }

    private readonly string _details;

    public AboutDialog()
    {
        InitializeComponent();
        VersionText.Text = $"Version {AppVersion}";
        CopyrightText.Text = "Copyright © 2026 MultiBoot-USB contributors.";

        string grub = "2.12";
        try { grub = BootBundle.Load(BootBundle.DefaultDirectory).Version.Replace("grub-", "").Split(' ')[^1]; }
        catch { /* bootfiles not present; fall back to the known version */ }

        ComponentsText.Text =
            $"GRUB {grub}\n" +
            "wimboot 2.9.0 (patched for GRUB 2.12 UEFI)\n" +
            "Syslinux memdisk 6.03\n" +
            $".NET {Environment.Version}";

        _details = $"MultiBoot USB {AppVersion}\n{ComponentsText.Text}\nOS: {Environment.OSVersion}";
    }

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Hyperlink { Tag: string url }) Open(url);
    }

    private void Website_Click(object sender, RoutedEventArgs e) => Open("https://radhwanal-hajjaj.github.io/MultiBoot-USB/");
    private void ReportProblem(object sender, RoutedEventArgs e) => Open("https://github.com/RadhwanAL-Hajjaj/MultiBoot-USB/issues");

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_details); } catch { /* clipboard may be locked */ }
    }

    internal static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { /* no browser / blocked */ }
    }
}
