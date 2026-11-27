using System.Globalization;
using System.Windows;
using MultiBoot.Core.WinSetup;

namespace MultiBoot.App;

public partial class WindowsOptionsDialog : Window
{
    public UnattendOptions Result { get; private set; }

    public WindowsOptionsDialog(string isoName, UnattendOptions current)
    {
        InitializeComponent();
        Result = current;
        IsoNameText.Text = isoName;

        var cultures = CultureInfo.GetCultures(CultureTypes.SpecificCultures).Select(c => c.Name).Order().ToList();
        LocaleBox.ItemsSource = cultures;
        KeyboardBox.ItemsSource = cultures;
        var zones = TimeZoneInfo.GetSystemTimeZones();
        TimeZoneBox.ItemsSource = zones;

        BypassChecks.IsChecked = current.BypassHardwareChecks;
        BypassOnline.IsChecked = current.BypassOnlineAccount;
        CreateLocal.IsChecked = current.LocalAccountName is not null;
        LocalName.Text = current.LocalAccountName ?? Environment.UserName;
        Privacy.IsChecked = current.MinimalPrivacy;
        SetRegion.IsChecked = current.Locale is not null || current.TimeZone is not null;
        LocaleBox.Text = current.Locale ?? CultureInfo.CurrentCulture.Name;
        KeyboardBox.Text = current.InputLocale ?? current.Locale ?? CultureInfo.CurrentCulture.Name;
        TimeZoneBox.SelectedItem = zones.FirstOrDefault(z => z.Id == (current.TimeZone ?? TimeZoneInfo.Local.Id));
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        string? name = CreateLocal.IsChecked == true ? LocalName.Text.Trim() : null;
        if (name is not null && AutounattendGenerator.ValidateAccountName(name) is { } why)
        {
            LocalNameError.Text = why;
            return;
        }
        bool region = SetRegion.IsChecked == true;
        var o = new UnattendOptions
        {
            BypassHardwareChecks = BypassChecks.IsChecked == true,
            BypassOnlineAccount = BypassOnline.IsChecked == true,
            LocalAccountName = name,
            MinimalPrivacy = Privacy.IsChecked == true,
            Locale = region && LocaleBox.Text.Trim().Length > 0 ? LocaleBox.Text.Trim() : null,
            InputLocale = region && KeyboardBox.Text.Trim().Length > 0 ? KeyboardBox.Text.Trim() : null,
            TimeZone = region ? (TimeZoneBox.SelectedItem as TimeZoneInfo)?.Id : null,
        };
        try { _ = AutounattendGenerator.Generate(o, MultiBoot.Core.Iso.CpuArch.X64); } // validates locale/time zone too
        catch (ArgumentException ex) { LocalNameError.Text = ex.Message; return; }
        Result = o;
        DialogResult = true;
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        Result = new UnattendOptions();
        DialogResult = true;
    }
}
