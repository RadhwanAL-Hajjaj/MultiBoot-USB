using System.Text;
using System.Xml;
using System.Xml.Linq;
using MultiBoot.Core.Iso;

namespace MultiBoot.Core.WinSetup;

/// <summary>Per-ISO Windows Setup customisation (Rufus-style). Every option is off by default.</summary>
public sealed record UnattendOptions
{
    /// <summary>Set HKLM\SYSTEM\Setup\LabConfig Bypass{TPM,SecureBoot,RAM,CPU,Storage}Check in the windowsPE pass.</summary>
    public bool BypassHardwareChecks { get; init; }
    /// <summary>Allow finishing OOBE without a Microsoft account / internet (OOBE\BypassNRO) and hide those screens.</summary>
    public bool BypassOnlineAccount { get; init; }
    /// <summary>Create this local administrator (no password stored; must set one at first sign-in). Null = don't create.</summary>
    public string? LocalAccountName { get; init; }
    /// <summary>Answer "send minimal diagnostic data" / skip the privacy questions (ProtectYourPC = 3).</summary>
    public bool MinimalPrivacy { get; init; }
    /// <summary>e.g. "en-US". Null = leave Setup's own language prompt.</summary>
    public string? Locale { get; init; }
    /// <summary>Keyboard layout, e.g. "0409:00000409" or "en-US". Null = same as <see cref="Locale"/>.</summary>
    public string? InputLocale { get; init; }
    /// <summary>Windows time zone id, e.g. "W. Europe Standard Time". Null = ask.</summary>
    public string? TimeZone { get; init; }

    public bool IsEmpty => !BypassHardwareChecks && !BypassOnlineAccount && LocalAccountName is null && !MinimalPrivacy && Locale is null && TimeZone is null;

    public static readonly string[] LabConfigChecks = ["BypassTPMCheck", "BypassSecureBootCheck", "BypassRAMCheck", "BypassCPUCheck", "BypassStorageCheck"];
}

/// <summary>
/// Generates an unattend.xml answer file for Windows Setup. The file is stored next to the ISO
/// (<c>name.iso.unattend.xml</c>); the WinPE hook passes it to Setup with <c>/unattend</c>, so the ISO stays unmodified.
/// </summary>
public static class AutounattendGenerator
{
    public const string SidecarSuffix = ".unattend.xml";
    private static readonly XNamespace U = "urn:schemas-microsoft-com:unattend";
    private static readonly XNamespace Wcm = "http://schemas.microsoft.com/WMIConfig/2002/State";

    private static readonly char[] BadNameChars = ['"', '/', '\\', '[', ']', ':', ';', '|', '=', ',', '+', '*', '?', '<', '>', '@', '%'];
    private static readonly string[] ReservedNames = ["administrator", "guest", "defaultaccount", "wdagutilityaccount", "system", "none", "user", "users", "administrators"];

    public static string SidecarPathFor(string isoPath) => isoPath + SidecarSuffix;

    public static string ArchitectureName(CpuArch arch) => arch switch
    {
        CpuArch.X64 => "amd64",
        CpuArch.X86 => "x86",
        CpuArch.Arm64 => "arm64",
        _ => throw new ArgumentException("Unknown architecture — cannot build an answer file for it", nameof(arch)),
    };

    /// <summary>Returns null if valid, otherwise why the name is not a usable Windows local account name.</summary>
    public static string? ValidateAccountName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Name is empty";
        if (name.Length > 20) return "Name is longer than 20 characters";
        if (name.IndexOfAny(BadNameChars) >= 0 || name.Any(char.IsControl)) return "Name contains a character Windows does not allow (\" / \\ [ ] : ; | = , + * ? < > @ %)";
        if (name.EndsWith('.') || name.Trim() != name) return "Name may not start/end with spaces or end with a dot";
        if (ReservedNames.Contains(name.ToLowerInvariant())) return $"\"{name}\" is reserved or already exists in Windows";
        return null;
    }

    private static void ValidateLocale(string? v, string what)
    {
        if (v is null) return;
        if (v.Length is 0 or > 40 || !v.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or ':' or ';' or '_'))
            throw new ArgumentException($"{what} '{v}' is not a valid locale/keyboard identifier");
    }

    public static string Generate(UnattendOptions o, CpuArch arch)
    {
        string a = ArchitectureName(arch);
        if (o.LocalAccountName is { } n && ValidateAccountName(n) is { } why) throw new ArgumentException(why);
        ValidateLocale(o.Locale, "Locale");
        ValidateLocale(o.InputLocale, "Keyboard");
        if (o.TimeZone is { } tz && (tz.Length > 64 || tz.Any(c => c is '<' or '>' or '&' || char.IsControl(c))))
            throw new ArgumentException($"Time zone '{tz}' is not valid");

        XElement Component(string name, params object?[] content) => new(U + "component",
            new XAttribute("name", name), new XAttribute("processorArchitecture", a),
            new XAttribute("publicKeyToken", "31bf3856ad364e35"), new XAttribute("language", "neutral"),
            new XAttribute("versionScope", "nonSxS"), content);

        XElement Cmd(string element, string pathElement, int order, string command) => new(U + element,
            new XAttribute(Wcm + "action", "add"), new XElement(U + "Order", order), new XElement(U + pathElement, command));

        var passes = new List<XElement>();

        // ---- windowsPE ----
        var pe = new List<XElement>();
        if (o.Locale is { } loc)
        {
            pe.Add(Component("Microsoft-Windows-International-Core-WinPE",
                new XElement(U + "SetupUILanguage", new XElement(U + "UILanguage", loc)),
                new XElement(U + "InputLocale", o.InputLocale ?? loc),
                new XElement(U + "SystemLocale", loc),
                new XElement(U + "UILanguage", loc),
                new XElement(U + "UserLocale", loc)));
        }
        if (o.BypassHardwareChecks)
        {
            int i = 1;
            pe.Add(Component("Microsoft-Windows-Setup",
                new XElement(U + "RunSynchronous", UnattendOptions.LabConfigChecks.Select(k =>
                    Cmd("RunSynchronousCommand", "Path", i++, $@"reg add HKLM\SYSTEM\Setup\LabConfig /v {k} /t REG_DWORD /d 1 /f")))));
        }
        if (pe.Count > 0) passes.Add(new XElement(U + "settings", new XAttribute("pass", "windowsPE"), pe));

        // ---- specialize ----
        if (o.BypassOnlineAccount)
        {
            passes.Add(new XElement(U + "settings", new XAttribute("pass", "specialize"),
                Component("Microsoft-Windows-Deployment",
                    new XElement(U + "RunSynchronous",
                        Cmd("RunSynchronousCommand", "Path", 1, @"reg add HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\OOBE /v BypassNRO /t REG_DWORD /d 1 /f")))));
        }

        // ---- oobeSystem ----
        var oobe = new List<XElement>();
        if (o.Locale is { } l2)
        {
            oobe.Add(Component("Microsoft-Windows-International-Core",
                new XElement(U + "InputLocale", o.InputLocale ?? l2),
                new XElement(U + "SystemLocale", l2),
                new XElement(U + "UILanguage", l2),
                new XElement(U + "UserLocale", l2)));
        }
        var shell = new List<object>();
        if (o.BypassOnlineAccount || o.MinimalPrivacy)
        {
            var oobeEl = new XElement(U + "OOBE");
            if (o.BypassOnlineAccount)
            {
                oobeEl.Add(new XElement(U + "HideOnlineAccountScreens", "true"));
                oobeEl.Add(new XElement(U + "HideWirelessSetupInOOBE", "true"));
            }
            if (o.MinimalPrivacy) oobeEl.Add(new XElement(U + "ProtectYourPC", 3));
            shell.Add(oobeEl);
        }
        if (o.TimeZone is { } tzId) shell.Add(new XElement(U + "TimeZone", tzId));
        if (o.LocalAccountName is { } user)
        {
            shell.Add(new XElement(U + "UserAccounts", new XElement(U + "LocalAccounts",
                new XElement(U + "LocalAccount", new XAttribute(Wcm + "action", "add"),
                    new XElement(U + "Name", user),
                    new XElement(U + "DisplayName", user),
                    new XElement(U + "Group", "Administrators"),
                    // No password is stored on the stick: blank now, Windows forces a new one at first sign-in.
                    new XElement(U + "Password", new XElement(U + "Value", ""), new XElement(U + "PlainText", "true"))))));
            shell.Add(new XElement(U + "FirstLogonCommands",
                Cmd("SynchronousCommand", "CommandLine", 1, $"net user \"{user}\" /logonpasswordchg:yes")));
        }
        if (shell.Count > 0) oobe.Add(Component("Microsoft-Windows-Shell-Setup", shell.ToArray()));
        if (oobe.Count > 0) passes.Add(new XElement(U + "settings", new XAttribute("pass", "oobeSystem"), oobe));

        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null),
            new XComment(" Generated by MultiBoot. The ISO is not modified; WinPE passes this file to Setup with /unattend. "),
            new XElement(U + "unattend", new XAttribute(XNamespace.Xmlns + "wcm", Wcm), passes));

        var sb = new StringBuilder();
        using (var w = XmlWriter.Create(sb, new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false), NewLineChars = "\r\n" }))
            doc.Save(w);
        // XmlWriter over a StringBuilder declares utf-16; the file is written as UTF-8.
        return sb.ToString().Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"");
    }

    /// <summary>Writes (or, for empty options, removes) the sidecar answer file next to an ISO.</summary>
    public static void WriteSidecar(string isoPath, UnattendOptions o, CpuArch arch, Action<string>? log = null)
    {
        string sidecar = SidecarPathFor(isoPath);
        if (o.IsEmpty)
        {
            if (File.Exists(sidecar)) { File.Delete(sidecar); log?.Invoke($"Removed {Path.GetFileName(sidecar)}"); }
            return;
        }
        File.WriteAllText(sidecar, Generate(o, arch), new UTF8Encoding(false));
        log?.Invoke($"Wrote {Path.GetFileName(sidecar)} ({Describe(o)})");
    }

    public static string Describe(UnattendOptions o) => string.Join(", ", new[]
    {
        o.BypassHardwareChecks ? "skip TPM/Secure Boot/RAM/CPU checks" : null,
        o.BypassOnlineAccount ? "no Microsoft account required" : null,
        o.LocalAccountName is { } n ? $"local admin '{n}'" : null,
        o.MinimalPrivacy ? "minimal diagnostics" : null,
        o.Locale is { } l ? $"locale {l}" : null,
        o.TimeZone is { } t ? $"time zone {t}" : null,
    }.Where(s => s is not null));
}
