using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;

namespace RoslynCodeLens;

/// <summary>
/// An <see cref="IAnalyzerAssemblyLoader"/> that shadow-copies analyzer and
/// source-generator assemblies into a temp directory before loading them, so the
/// originals in a project's <c>bin</c>/<c>obj</c> are never locked.
///
/// Roslyn's default loader (used by <c>MSBuildWorkspace</c>) loads analyzer and
/// generator assemblies straight out of <c>bin\Debug</c> into a non-collectible
/// <see cref="AssemblyLoadContext"/>. On Windows that holds a file lock for the
/// life of the process, so a later <c>dotnet build</c> fails with MSB3027
/// ("file is locked by 'roslyn-codelens'"). Visual Studio and Rider avoid this by
/// shadow-copying; this type does the same for a plain MSBuildWorkspace host.
///
/// The loader is a process-wide singleton (see <see cref="Shared"/>) because
/// assemblies loaded here cannot be unloaded anyway, so a per-solution loader
/// would add complexity with no benefit. Set the <c>ROSLYN_CODELENS_DISABLE_SHADOW_COPY</c>
/// environment variable to fall back to the default (locking) behavior.
/// </summary>
public sealed class ShadowCopyAnalyzerAssemblyLoader : IAnalyzerAssemblyLoader, IDisposable
{
    /// <summary>
    /// Whether shadow-copying is enabled. True unless the
    /// <c>ROSLYN_CODELENS_DISABLE_SHADOW_COPY</c> environment variable is set.
    /// </summary>
    public static bool Enabled { get; } =
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ROSLYN_CODELENS_DISABLE_SHADOW_COPY"));

    private static readonly Lazy<ShadowCopyAnalyzerAssemblyLoader> LazyShared =
        new(static () => new ShadowCopyAnalyzerAssemblyLoader(), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Process-wide shared loader; one shadow directory per process. Created lazily so
    /// nothing is set up (including the load-context hook) when shadow-copying is
    /// disabled and the loader is never used.
    /// </summary>
    public static ShadowCopyAnalyzerAssemblyLoader Shared => LazyShared.Value;

    private readonly string _shadowRoot;

    // Source directory -> shadow directory. The Lazy is a completion barrier: the
    // parallel warmup compilation (CompileAllParallelAsync) can hit the same source
    // directory from several threads at once, and they must all wait for a single
    // copy rather than race on a half-populated shadow directory.
    private readonly ConcurrentDictionary<string, Lazy<string>> _shadowDirs =
        new(StringComparer.OrdinalIgnoreCase);

    // Original assembly full path -> loaded assembly, so repeated loads of the same
    // analyzer return the identical Assembly instance.
    private readonly ConcurrentDictionary<string, Lazy<Assembly>> _assemblies =
        new(StringComparer.OrdinalIgnoreCase);

    // Simple assembly name -> original full path, populated by AddDependencyLocation.
    // Lets the resolve fallback below satisfy a dependency that lives in a different
    // directory than the analyzer that needs it (some NuGet analyzer layouts).
    private readonly ConcurrentDictionary<string, string> _dependencyPaths =
        new(StringComparer.OrdinalIgnoreCase);

    public ShadowCopyAnalyzerAssemblyLoader()
    {
        _shadowRoot = Path.Combine(
            Path.GetTempPath(), "roslyn-codelens-shadow", Guid.NewGuid().ToString("N"));
        AssemblyLoadContext.Default.Resolving += ResolveDependency;
    }

    /// <summary>Temp directory that holds the shadow copies. Exposed for tests.</summary>
    public string ShadowRoot => _shadowRoot;

    public void AddDependencyLocation(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
            return;

        var name = Path.GetFileNameWithoutExtension(fullPath);
        if (!string.IsNullOrEmpty(name))
            _dependencyPaths[name] = fullPath;
    }

    public Assembly LoadFromPath(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);
        return _assemblies.GetOrAdd(
            normalized,
            key => new Lazy<Assembly>(() => LoadShadowed(key), LazyThreadSafetyMode.ExecutionAndPublication))
            .Value;
    }

    private Assembly LoadShadowed(string originalPath)
    {
        try
        {
            var shadowPath = GetShadowCopyPath(originalPath);
            return Assembly.LoadFrom(shadowPath);
        }
        catch (Exception ex)
        {
            // Never fail analyzer loading because shadow-copying hit a snag; fall back
            // to loading the original in place (this locks it, i.e. pre-fix behavior).
            Console.Error.WriteLine(
                $"[roslyn-codelens] Shadow-copy failed for '{originalPath}' ({ex.GetType().Name}: {ex.Message}); loading in place.");
            return Assembly.LoadFrom(originalPath);
        }
    }

    // Ensures the directory containing originalPath has been mirrored, and returns
    // the shadow path of that specific file. Dependencies that sit alongside the
    // assembly are copied too, so Assembly.LoadFrom's directory probing resolves
    // them from the shadow copy instead of the (locked) original directory.
    private string GetShadowCopyPath(string originalPath)
    {
        var sourceDir = Path.GetFullPath(Path.GetDirectoryName(originalPath)!);
        var shadowDir = _shadowDirs.GetOrAdd(
            sourceDir,
            dir => new Lazy<string>(() => MirrorDirectory(dir), LazyThreadSafetyMode.ExecutionAndPublication))
            .Value;
        return Path.Combine(shadowDir, Path.GetFileName(originalPath));
    }

    private string MirrorDirectory(string sourceDir)
    {
        var shadowDir = Path.Combine(_shadowRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(shadowDir);

        // Top-level assemblies and their symbols.
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var ext = Path.GetExtension(file);
            if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase))
            {
                CopyFile(file, Path.Combine(shadowDir, Path.GetFileName(file)));
            }
        }

        // Satellite (localized) resource assemblies live in <culture>/X.resources.dll
        // subfolders; mirror any that exist so localized diagnostics keep working.
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
        {
            var satellites = Directory.GetFiles(sub, "*.resources.dll");
            if (satellites.Length == 0)
                continue;

            var shadowSub = Path.Combine(shadowDir, Path.GetFileName(sub));
            Directory.CreateDirectory(shadowSub);
            foreach (var satellite in satellites)
                CopyFile(satellite, Path.Combine(shadowSub, Path.GetFileName(satellite)));
        }

        return shadowDir;
    }

    private static void CopyFile(string source, string destination)
    {
        // Open the source read-only with a fully permissive share mode so copying can
        // never lock it (and so we can copy a file that is itself being written).
        using var src = new FileStream(
            source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = new FileStream(
            destination, FileMode.Create, FileAccess.Write, FileShare.None);
        src.CopyTo(dst);
    }

    // Resolves an analyzer dependency that could not be found by normal probing —
    // e.g. a dependency in a different directory than the analyzer. Only fires for
    // assemblies we were told about via AddDependencyLocation; everything else
    // (host Roslyn, framework assemblies) returns null and resolves normally.
    private Assembly? ResolveDependency(AssemblyLoadContext context, AssemblyName name)
    {
        var simpleName = name.Name;
        if (simpleName is null || !_dependencyPaths.TryGetValue(simpleName, out var originalPath))
            return null;
        if (!File.Exists(originalPath))
            return null;

        try
        {
            return LoadFromPath(originalPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"[roslyn-codelens] Failed to resolve analyzer dependency '{name.Name}' from '{originalPath}': {ex.Message}");
            return null;
        }
    }

    public void Dispose()
    {
        AssemblyLoadContext.Default.Resolving -= ResolveDependency;
        try
        {
            if (Directory.Exists(_shadowRoot))
                Directory.Delete(_shadowRoot, recursive: true);
        }
        catch (IOException)
        {
            // Loaded copies can't be deleted until the process exits; the OS reclaims
            // the temp directory eventually. Best-effort only.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
