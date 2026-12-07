using System.Buffers.Binary;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Readers;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnrealAssetScout.Export.Processors;

namespace UnrealAssetScout.Tests;

public sealed class MaterialShaderDiagnosticTests
{
    private static string Selection(TempDir directory, string[] sources)
    {
        var path = directory.File("materials.json");
        File.WriteAllText(path, JsonConvert.SerializeObject(new
        { schema = "uas.material_shader_diagnostic.selection.v1", source_objects = sources }));
        return path;
    }

    [Fact]
    public void SelectionIsExplicitAndNonemptyButDoesNotHardcodeSeven()
    {
        using var directory = new TempDir();
        var path = Selection(directory, ["/Game/Materials/M_A"]);
        Assert.Equal(new[] { "/Game/Materials/M_A" }, MaterialShaderDiagnostic.ReadSelection(path).Sources);
        Selection(directory, []);
        Assert.Throws<InvalidDataException>(() => MaterialShaderDiagnostic.ReadSelection(path));
    }

    [Theory]
    [InlineData("/Game/Materials/*")]
    [InlineData("/Game/Materials/M_A.M_A")]
    [InlineData("/Game/../M_A")]
    [InlineData("/Game//M_A")]
    [InlineData("/Game/Materials/M_A.uasset")]
    public void SelectionRejectsFiltersObjectsAndEscapedPackages(string source)
    {
        using var directory = new TempDir();
        var path = Selection(directory, [source]);
        Assert.Throws<InvalidDataException>(() => MaterialShaderDiagnostic.ReadSelection(path));
    }

    [Fact]
    public void SelectionRejectsCaseInsensitiveDuplicatesAndEscapedReport()
    {
        using var directory = new TempDir();
        var path = Selection(directory, ["/Game/M_A", "/Game/m_a"]);
        Assert.Throws<InvalidDataException>(() => MaterialShaderDiagnostic.ReadSelection(path));
        File.WriteAllText(path, "{\"schema\":\"uas.material_shader_diagnostic.selection.v1\",\"source_objects\":[\"/Game/M_A\"],\"report_name\":\"../escape.json\"}");
        Assert.Throws<InvalidDataException>(() => MaterialShaderDiagnostic.ReadSelection(path));
    }

    [Fact]
    public void CliIsDefaultOffAndRejectsNonJsonOrIncrementalFlags()
    {
        using var directory = new TempDir();
        var selection = Selection(directory, ["/Game/M_A"]);
        string[] Args(string mode, params string[] extra) => ["export", mode, "--paks", directory.Path,
            "--game", "GAME_ArcRaiders", "--output", Path.Combine(directory.Path, "output"), "--no-log", .. extra];
        Assert.Null(ConfigOptionsSupport.ParseArgs(Args("json"))!.MaterialShaderDiagnosticSelection);
        Assert.Equal(selection, ConfigOptionsSupport.ParseArgs(Args("json", "--material-shader-diagnostic", selection))!.MaterialShaderDiagnosticSelection);
        foreach (var flag in new[] { "--rebuild", "--dry-run", "--accept-tool-version", "--script-bytecode" })
            Assert.Null(ConfigOptionsSupport.ParseArgs(Args("json", "--material-shader-diagnostic", selection, flag)));
        Assert.Null(ConfigOptionsSupport.ParseArgs(Args("raw", "--material-shader-diagnostic", selection)));
        Assert.Null(ConfigOptionsSupport.ParseArgs(Args("json", "--material-shader-diagnostic", selection, "--filter", ".*")));
    }

    private static FAssetArchive Archive(params int[] words)
    {
        var bytes = new byte[words.Length * sizeof(int)];
        for (var index = 0; index < words.Length; index++)
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(index * sizeof(int)), words[index]);
        return new FAssetArchive(new FByteArchive("MaterialShaderReadTest", bytes,
            new VersionContainer(EGame.GAME_ArcRaiders)), null);
    }

    [Fact]
    public void ZeroRequiresAnActuallyReadCountAndTheExactRange()
    {
        using var archive = Archive(0);
        var observation = new FMaterialShaderReadDiagnostic();
        observation.Begin(0, 4, 128);
        new UMaterialInterface().DeserializeInlineShaderMaps(archive, new List<FMaterialResource>(), observation);
        observation.Complete(archive.Position);
        Assert.Equal("complete_zero", observation.State);
        Assert.Equal(0, observation.DeclaredResourceCount);
        Assert.Equal(4, observation.LastReadOffset);
        Assert.Equal(128, observation.ArchiveAbsoluteOffset);
        var unread = new FMaterialShaderReadDiagnostic();
        Assert.Equal("not_requested", unread.State);
        Assert.Throws<InvalidDataException>(() => unread.Complete(0));
        observation.Begin(0, 8, 0);
        Assert.Throws<InvalidDataException>(() => observation.Complete(4));
    }

    [Fact]
    public void NegativeOrTruncatedCountIsNeverCompleteZero()
    {
        foreach (var words in new[] { new[] { -1 }, Array.Empty<int>() })
        {
            using var archive = Archive(words);
            var observation = new FMaterialShaderReadDiagnostic();
            observation.Begin(0, archive.Length, 0);
            var error = Assert.ThrowsAny<Exception>(() =>
                new UMaterialInterface().DeserializeInlineShaderMaps(archive, new List<FMaterialResource>(), observation));
            observation.Fail(error, archive.Position);
            Assert.Equal("partial_or_failed", observation.State);
            Assert.False(observation.InlineMapsReadComplete);
        }
    }

    [Fact]
    public void FailedResourceIsRetainedWithItsIndexAndOffsets()
    {
        // count=1, proxy name/loc arrays and NumBytes=0, cooked=true,
        // valid=true, then truncate the shader-map identity itself.
        using var archive = Archive(1, 0, 0, 0, 1, 1);
        var observation = new FMaterialShaderReadDiagnostic();
        observation.Begin(0, archive.Length, 0);
        var loaded = new List<FMaterialResource>();
        var error = Assert.ThrowsAny<Exception>(() => new UMaterialInterface().DeserializeInlineShaderMaps(archive, loaded, observation));
        observation.Fail(error, archive.Position);
        Assert.Empty(loaded);
        var partial = Assert.Single(observation.AttemptedResources);
        Assert.Equal(0, observation.FailedResourceIndex);
        Assert.Equal(1, observation.DeclaredResourceCount);
        Assert.Equal(0, observation.SuccessfulResourceCount);
        Assert.Equal("partial_or_failed", partial.ReadState);
        Assert.Equal(16, partial.ReadStartOffset);
        Assert.Equal(24, partial.ReadEndOffset);
        Assert.NotNull(observation.ErrorType);
        Assert.Equal("partial_or_failed", partial.LoadedShaderMap!.ShaderMapIdReadState);
    }

    [Fact]
    public void CompleteResourceReadStillDistinguishesUncookedAndInvalidShaderMaps()
    {
        foreach (var words in new[] { new[] { 1, 0, 0, 0, 0 }, new[] { 1, 0, 0, 0, 1, 0 } })
        {
            using var archive = Archive(words);
            var observation = new FMaterialShaderReadDiagnostic();
            observation.Begin(0, archive.Length, 0);
            new UMaterialInterface().DeserializeInlineShaderMaps(archive, new List<FMaterialResource>(), observation);
            observation.Complete(archive.Position);
            Assert.Equal("complete_n", observation.State);
            var resource = Assert.Single(observation.AttemptedResources);
            Assert.Equal(words.Length == 5 ? "not_cooked" : "invalid_shader_map", resource.ReadState);
            Assert.Null(resource.LoadedShaderMap);
        }
    }

    [Fact]
    public void DefaultJsonDoesNotAcquireDiagnosticProperties()
    {
        var material = new UMaterial();
        var json = JsonConvert.SerializeObject(material);
        Assert.DoesNotContain("ShaderReadDiagnostic", json);
        var resource = JObject.FromObject(new FMaterialResource());
        Assert.Null(resource["ReadState"]);
        Assert.Null(resource["WasCooked"]);
        Assert.False(MaterialShaderDiagnostic.IsCompleteState("not_requested"));
        Assert.False(MaterialShaderDiagnostic.IsCompleteState("version_unsupported"));
        Assert.False(MaterialShaderDiagnostic.IsCompleteState("partial_or_failed"));
    }

    [Fact]
    public void UnknownCodeAndUnsupportedReadsCannotBeReportedAsInlineOrZero()
    {
        using var directory = new TempDir();
        var summary = MaterialShaderDiagnostic.SummarizeResource(new FMaterialResource(), directory.Path, "fixture");
        Assert.Equal("not_read", summary["code_storage"]);
        Assert.Equal("not_available", summary["uniform_parse_status"]);
        Assert.Null(summary["shader_map_id"]);
        var observation = new FMaterialShaderReadDiagnostic();
        observation.Unsupported(4, 12, 0);
        Assert.Equal("version_unsupported", observation.State);
        Assert.Null(observation.DeclaredResourceCount);
        Assert.False(observation.MaterialTailReadComplete);
    }
}
