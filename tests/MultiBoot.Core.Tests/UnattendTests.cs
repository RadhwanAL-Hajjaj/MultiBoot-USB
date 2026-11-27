using System.Xml.Linq;
using MultiBoot.Core.Boot;
using MultiBoot.Core.Iso;
using MultiBoot.Core.WinSetup;

namespace MultiBoot.Core.Tests;

public class UnattendTests
{
    private static readonly XNamespace U = "urn:schemas-microsoft-com:unattend";
    private static readonly XNamespace Wcm = "http://schemas.microsoft.com/WMIConfig/2002/State";

    private static XDocument Gen(UnattendOptions o, CpuArch a = CpuArch.X64) => XDocument.Parse(AutounattendGenerator.Generate(o, a));
    private static XElement? Pass(XDocument d, string pass) => d.Root!.Elements(U + "settings").SingleOrDefault(s => (string?)s.Attribute("pass") == pass);
    private static XElement? Comp(XElement? pass, string name) => pass?.Elements(U + "component").SingleOrDefault(c => (string?)c.Attribute("name") == name);

    [Fact]
    public void Empty_options_produce_valid_empty_answer_file()
    {
        var d = Gen(new UnattendOptions());
        Assert.Equal(U + "unattend", d.Root!.Name);
        Assert.Empty(d.Root.Elements(U + "settings"));
        Assert.True(new UnattendOptions().IsEmpty);
    }

    [Fact]
    public void Hardware_bypass_sets_all_labconfig_keys_in_windowsPE()
    {
        var d = Gen(new UnattendOptions { BypassHardwareChecks = true });
        var setup = Comp(Pass(d, "windowsPE"), "Microsoft-Windows-Setup")!;
        var cmds = setup.Descendants(U + "RunSynchronousCommand").ToList();
        Assert.Equal(5, cmds.Count);
        Assert.Equal([1, 2, 3, 4, 5], cmds.Select(c => (int)c.Element(U + "Order")!));
        Assert.All(cmds, c => Assert.Equal("add", (string?)c.Attribute(Wcm + "action")));
        foreach (var key in UnattendOptions.LabConfigChecks)
            Assert.Contains(cmds, c => c.Element(U + "Path")!.Value == $@"reg add HKLM\SYSTEM\Setup\LabConfig /v {key} /t REG_DWORD /d 1 /f");
        Assert.Null(Pass(d, "oobeSystem"));
    }

    [Fact]
    public void Online_account_bypass_uses_specialize_and_hides_screens()
    {
        var d = Gen(new UnattendOptions { BypassOnlineAccount = true });
        var dep = Comp(Pass(d, "specialize"), "Microsoft-Windows-Deployment")!;
        Assert.Contains(@"OOBE /v BypassNRO /t REG_DWORD /d 1", dep.Descendants(U + "Path").Single().Value);
        var oobe = Comp(Pass(d, "oobeSystem"), "Microsoft-Windows-Shell-Setup")!.Element(U + "OOBE")!;
        Assert.Equal("true", oobe.Element(U + "HideOnlineAccountScreens")!.Value);
        Assert.Equal("true", oobe.Element(U + "HideWirelessSetupInOOBE")!.Value);
    }

    [Fact]
    public void Local_account_has_no_password_and_must_change_it()
    {
        var d = Gen(new UnattendOptions { LocalAccountName = "Rez" });
        var shell = Comp(Pass(d, "oobeSystem"), "Microsoft-Windows-Shell-Setup")!;
        var acct = shell.Descendants(U + "LocalAccount").Single();
        Assert.Equal("Rez", acct.Element(U + "Name")!.Value);
        Assert.Equal("Administrators", acct.Element(U + "Group")!.Value);
        Assert.Equal("", acct.Element(U + "Password")!.Element(U + "Value")!.Value);
        Assert.Equal("net user \"Rez\" /logonpasswordchg:yes", shell.Descendants(U + "CommandLine").Single().Value);
    }

    [Fact]
    public void Locale_and_timezone_go_to_both_passes()
    {
        var d = Gen(new UnattendOptions { Locale = "de-DE", InputLocale = "0407:00000407", TimeZone = "W. Europe Standard Time", MinimalPrivacy = true });
        var pe = Comp(Pass(d, "windowsPE"), "Microsoft-Windows-International-Core-WinPE")!;
        Assert.Equal("de-DE", pe.Element(U + "SetupUILanguage")!.Element(U + "UILanguage")!.Value);
        Assert.Equal("0407:00000407", pe.Element(U + "InputLocale")!.Value);
        var intl = Comp(Pass(d, "oobeSystem"), "Microsoft-Windows-International-Core")!;
        Assert.Equal("de-DE", intl.Element(U + "UserLocale")!.Value);
        var shell = Comp(Pass(d, "oobeSystem"), "Microsoft-Windows-Shell-Setup")!;
        Assert.Equal("W. Europe Standard Time", shell.Element(U + "TimeZone")!.Value);
        Assert.Equal("3", shell.Element(U + "OOBE")!.Element(U + "ProtectYourPC")!.Value);
    }

    [Theory]
    [InlineData(CpuArch.X64, "amd64")]
    [InlineData(CpuArch.X86, "x86")]
    [InlineData(CpuArch.Arm64, "arm64")]
    public void Components_carry_the_iso_architecture(CpuArch arch, string expected)
    {
        var d = Gen(new UnattendOptions { BypassHardwareChecks = true, LocalAccountName = "a1", Locale = "en-US" }, arch);
        var comps = d.Descendants(U + "component").ToList();
        Assert.NotEmpty(comps);
        Assert.All(comps, c =>
        {
            Assert.Equal(expected, (string?)c.Attribute("processorArchitecture"));
            Assert.Equal("31bf3856ad364e35", (string?)c.Attribute("publicKeyToken"));
        });
    }

    [Fact]
    public void Unknown_architecture_is_rejected() =>
        Assert.Throws<ArgumentException>(() => AutounattendGenerator.Generate(new UnattendOptions { BypassHardwareChecks = true }, CpuArch.Unknown));

    [Theory]
    [InlineData("")]
    [InlineData("Administrator")]
    [InlineData("guest")]
    [InlineData("a/b")]
    [InlineData("bad@name")]
    [InlineData("ends.")]
    [InlineData("thisnameiswaytoolong12")]
    public void Bad_account_names_are_rejected(string name)
    {
        Assert.NotNull(AutounattendGenerator.ValidateAccountName(name));
        Assert.Throws<ArgumentException>(() => AutounattendGenerator.Generate(new UnattendOptions { LocalAccountName = name }, CpuArch.X64));
    }

    [Fact]
    public void Xml_special_characters_are_escaped_not_injected()
    {
        // A time zone with XML metacharacters is refused; a name with & is allowed by Windows and must be escaped.
        Assert.Throws<ArgumentException>(() => AutounattendGenerator.Generate(new UnattendOptions { TimeZone = "</TimeZone><x>" }, CpuArch.X64));
        var xml = AutounattendGenerator.Generate(new UnattendOptions { LocalAccountName = "Tom & Jo" }, CpuArch.X64);
        Assert.Contains("Tom &amp; Jo", xml);
        Assert.Equal("Tom & Jo", XDocument.Parse(xml).Descendants(U + "Name").Single().Value);
    }

    [Fact]
    public void Output_declares_utf8()
    {
        var xml = AutounattendGenerator.Generate(new UnattendOptions { MinimalPrivacy = true }, CpuArch.X64);
        Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", xml);
    }

    [Fact]
    public void Sidecar_written_next_to_iso_and_removed_when_cleared()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mbua_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string iso = Path.Combine(dir, "Win11.iso");
            File.WriteAllBytes(iso, [1]);
            AutounattendGenerator.WriteSidecar(iso, new UnattendOptions { BypassHardwareChecks = true }, CpuArch.X64);
            string sidecar = iso + ".unattend.xml";
            Assert.True(File.Exists(sidecar));
            Assert.NotEqual(0xEF, File.ReadAllBytes(sidecar)[0]); // no BOM: WinPE copy + Setup parse as plain UTF-8
            AutounattendGenerator.WriteSidecar(iso, new UnattendOptions(), CpuArch.X64);
            Assert.False(File.Exists(sidecar));
            Assert.True(File.Exists(iso)); // never touches the ISO
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void WinPE_hook_passes_sidecar_to_setup()
    {
        var cmd = WindowsIsoHook.MbSetupCmd;
        Assert.Contains("\"%DATA%%ISO%.unattend.xml\" X:\\unattend.xml", cmd);
        Assert.Contains("set UNATTEND=/unattend:X:\\unattend.xml", cmd);
        Assert.Contains("X:\\setup.exe %UNATTEND%", cmd);
        Assert.Equal(AutounattendGenerator.SidecarSuffix, ".unattend.xml");
    }
}
