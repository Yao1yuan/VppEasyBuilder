using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Win32;

namespace VppEasyBuilder;

/// <summary>
/// Makes the app run against WHATEVER VisionPro version is installed on the target machine,
/// instead of only the exact assembly version it was compiled against (71.0.0.0).
///
/// How: the CLR raises <see cref="AppDomain.AssemblyResolve"/> only when normal binding fails —
/// e.g. the exe asks for Cognex.VisionPro.Core 71.0.0.0 but the machine has 71.2.0.0 in the GAC.
/// We then hand back (1) the copy already loaded in this process, if any — so there is never a
/// second instance of a Cognex assembly ("CogJobManager cannot be converted to CogJobManager");
/// or (2) the file from the locally installed VisionPro folders, whatever its version.
///
/// IMPORTANT: this class must not reference any Cognex type, because it is installed before any
/// Cognex assembly has been resolved. Install() must run before the first Cognex type is touched.
/// </summary>
internal static class CognexAssemblyResolver
{
    private static bool _installed;
    private static readonly object Gate = new();

    /// <summary>Human-readable notes (version substitutions, duplicates) collected for the UI log.</summary>
    internal static readonly List<string> Notes = new();

    /// <summary>VisionPro install root (e.g. C:\Program Files\Cognex\VisionPro), or null if not found.</summary>
    internal static string? InstallRoot { get; private set; }

    /// <summary>Folders that contain the VisionPro managed assemblies, in search order.</summary>
    internal static IReadOnlyList<string> AssemblyDirs { get; private set; } = Array.Empty<string>();

    internal static void Install()
    {
        lock (Gate)
        {
            if (_installed) return;
            _installed = true;
            InstallRoot = FindInstallRoot();
            AssemblyDirs = InstallRoot == null
                ? Array.Empty<string>()
                : new[] { Path.Combine(InstallRoot, "ReferencedAssemblies"), Path.Combine(InstallRoot, "bin") }
                    .Where(Directory.Exists).ToArray();
            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
        }
    }

    /// <summary>
    /// Locates the VisionPro root. Order: VPRO_ROOT env var (set by the VisionPro installer),
    /// HKLM\SOFTWARE\Cognex\VisionPro\VPROINSTDIR + "VisionPro", then the default path.
    /// </summary>
    private static string? FindInstallRoot()
    {
        var candidates = new List<string?>
        {
            Environment.GetEnvironmentVariable("VPRO_ROOT"),
        };
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Cognex\VisionPro");
            if (key?.GetValue("VPROINSTDIR") is string inst && inst.Length > 0)
                candidates.Add(Path.Combine(inst, "VisionPro"));
        }
        catch { /* no registry access — fall through */ }
        candidates.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Cognex", "VisionPro"));

        return candidates
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!.TrimEnd('\\', '/'))
            .FirstOrDefault(c => Directory.Exists(Path.Combine(c, "ReferencedAssemblies"))
                              || Directory.Exists(Path.Combine(c, "bin")));
    }

    private static Assembly? OnAssemblyResolve(object? sender, ResolveEventArgs args)
    {
        AssemblyName requested;
        try { requested = new AssemblyName(args.Name); }
        catch { return null; }

        string? name = requested.Name;
        if (name == null || !name.StartsWith("Cognex", StringComparison.OrdinalIgnoreCase)) return null;
        // Satellite resource assemblies are optional; let the CLR fall back to neutral resources.
        if (name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase)) return null;

        // 1) Reuse an already-loaded copy of the same simple name — never load a second instance.
        var already = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => !a.IsDynamic &&
                                 string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase));
        if (already != null)
        {
            NoteSubstitution(requested, already.GetName());
            return already;
        }

        // Assembly.Load below can fail and re-raise AssemblyResolve for the same name; don't recurse.
        _resolving ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!_resolving.Add(name)) return null;
        try
        {
            // 2) Load the installed file, whatever its version. Assembly.Load(identity) first so a
            //    GAC copy binds in the default context (same instance normal references would get).
            foreach (string dir in AssemblyDirs)
            {
                string path = Path.Combine(dir, name + ".dll");
                if (!File.Exists(path)) continue;
                try
                {
                    AssemblyName found = AssemblyName.GetAssemblyName(path);
                    Assembly asm;
                    try { asm = Assembly.Load(found); }
                    catch (FileNotFoundException) { asm = Assembly.LoadFrom(path); }
                    NoteSubstitution(requested, asm.GetName());
                    return asm;
                }
                catch { /* try next folder */ }
            }
            return null;
        }
        finally { _resolving.Remove(name); }
    }

    [ThreadStatic] private static HashSet<string>? _resolving;

    private static void NoteSubstitution(AssemblyName requested, AssemblyName actual)
    {
        if (requested.Version == null || requested.Version == actual.Version) return;
        string note = $"{requested.Name}: built against {requested.Version}, using installed {actual.Version}";
        lock (Notes) { if (!Notes.Contains(note)) Notes.Add(note); }
    }

    /// <summary>
    /// Startup diagnostics: stray Cognex DLLs next to the exe (the cause of duplicate-instance
    /// errors) and Cognex assemblies loaded twice from different files.
    /// </summary>
    internal static IEnumerable<string> Diagnose()
    {
        if (InstallRoot == null)
            yield return "[Warning] VisionPro installation not found (VPRO_ROOT / registry / Program Files). " +
                         "Install VisionPro on this machine.";
        else
            yield return $"[System] VisionPro found at {InstallRoot}";

        string appDir = AppDomain.CurrentDomain.BaseDirectory;
        var stray = Directory.Exists(appDir)
            ? Directory.GetFiles(appDir, "Cognex*.dll").Select(Path.GetFileName).ToList()
            : new List<string?>();
        if (stray.Count > 0)
            yield return $"[Warning] {stray.Count} Cognex DLL(s) found next to the exe (e.g. {stray[0]}). " +
                         "They can clash with the installed VisionPro and cause 'X cannot be converted to X' " +
                         "errors. Remove them — the app uses the installed VisionPro.";

        var dupes = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && a.GetName().Name.StartsWith("Cognex", StringComparison.OrdinalIgnoreCase))
            .GroupBy(a => a.GetName().Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);
        foreach (var g in dupes)
            yield return $"[Warning] {g.Key} is loaded {g.Count()} times (" +
                         string.Join(", ", g.Select(a => a.GetName().Version)) + "). Expect type-conversion errors.";

        lock (Notes)
            foreach (string n in Notes)
                yield return "[System] Version adapted — " + n;
    }
}
