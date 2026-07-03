using Microsoft.CodeAnalysis.Diagnostics;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests;

/// <summary>
/// Verifies that analyzer/source-generator assemblies are loaded from a shadow copy
/// rather than from the project's bin/obj, which is what prevents the original DLLs
/// from being locked and breaking a concurrent `dotnet build` (issue #254).
///
/// File locking is only enforced on Windows, so these tests assert on the *provenance*
/// of the loaded assembly (its Location is the shadow copy) instead of trying to
/// delete a locked file — that assertion is meaningful on every platform, including
/// the Linux CI runners.
/// </summary>
[Collection("TestSolution")]
public class ShadowCopyAnalyzerAssemblyLoaderTests
{
    private readonly TestSolutionFixture _fixture;

    public ShadowCopyAnalyzerAssemblyLoaderTests(TestSolutionFixture fixture)
    {
        _fixture = fixture;
    }

    // TestLib references Microsoft.CodeAnalysis.NetAnalyzers, so it always has at least
    // one file-based analyzer reference. NetAnalyzers is not loaded into the test host
    // by default, so shadow-loading it produces a shadow Location we can assert on.
    private AnalyzerFileReference GetTestLibAnalyzerReference()
    {
        var project = _fixture.Loaded.Solution.Projects
            .First(p => string.Equals(p.Name, "TestLib", StringComparison.Ordinal));
        var fileReferences = project.AnalyzerReferences.OfType<AnalyzerFileReference>().ToList();

        Assert.NotEmpty(fileReferences);
        return fileReferences.FirstOrDefault(r =>
            r.FullPath.Contains("netanalyzers", StringComparison.OrdinalIgnoreCase))
            ?? fileReferences[0];
    }

    [Fact]
    public void AnalyzerReferences_AreRewritten_ToUseSharedShadowLoader()
    {
        var project = _fixture.Loaded.Solution.Projects
            .First(p => string.Equals(p.Name, "TestLib", StringComparison.Ordinal));
        var fileReferences = project.AnalyzerReferences.OfType<AnalyzerFileReference>().ToList();

        Assert.NotEmpty(fileReferences);
        Assert.All(fileReferences, reference =>
            Assert.Same(ShadowCopyAnalyzerAssemblyLoader.Shared, reference.AssemblyLoader));
    }

    [Fact]
    public void LoadedAnalyzerAssembly_ComesFromShadowCopy_NotOriginalDirectory()
    {
        var reference = GetTestLibAnalyzerReference();

        var assembly = reference.AssemblyLoader.LoadFromPath(reference.FullPath);

        Assert.StartsWith(
            ShadowCopyAnalyzerAssemblyLoader.Shared.ShadowRoot,
            assembly.Location,
            StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(
            Path.GetDirectoryName(reference.FullPath),
            Path.GetDirectoryName(assembly.Location));
    }

    [Fact]
    public void LoadFromPath_ReturnsSameInstanceForSamePath()
    {
        var reference = GetTestLibAnalyzerReference();

        var first = ShadowCopyAnalyzerAssemblyLoader.Shared.LoadFromPath(reference.FullPath);
        var second = ShadowCopyAnalyzerAssemblyLoader.Shared.LoadFromPath(reference.FullPath);

        Assert.Same(first, second);
    }
}
