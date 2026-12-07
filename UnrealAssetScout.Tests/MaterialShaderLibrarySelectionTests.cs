using System.Buffers.Binary;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Shaders;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json.Linq;
using UnrealAssetScout.Export.Processors;

namespace UnrealAssetScout.Tests;

public sealed class MaterialShaderLibrarySelectionTests
{
    private static FIoStoreShaderCodeArchive Library(int frequency = 3, uint mapOffset = 0, uint groupIndex = 0, uint nextOffset = 4)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
        {
            writer.Write(1); writer.Write(new byte[20]); // map hash
            writer.Write(2); writer.Write(new byte[40]); // shader hashes
            writer.Write(1); writer.Write(new byte[12]); // group chunk id
            writer.Write(1); writer.Write(mapOffset); writer.Write(2u); // map
            writer.Write(2);
            writer.Write((ulong)frequency | ((ulong)groupIndex << 4));
            writer.Write(3UL | ((ulong)nextOffset << 34));
            writer.Write(1); writer.Write(2u); writer.Write(2u); writer.Write(8u); writer.Write(8u); // group
            writer.Write(4); foreach (var index in new uint[] { 0, 1, 0, 1 }) writer.Write(index);
        }
        using var archive = new FByteArchive("selected-library-fixture", stream.ToArray(), new VersionContainer(EGame.GAME_ArcRaiders));
        return new FIoStoreShaderCodeArchive(archive);
    }

    [Fact]
    public void ExactMapIndirectionAndNeighborBoundsProducePixelSlice()
    {
        var library = Library();
        var first = MaterialShaderLibrarySelection.PlanSlice(library, 0, 0);
        Assert.Equal((0, 0, 0, 4), (first.LibraryShaderIndex, first.GroupIndex, first.Offset, first.Size));
        var last = MaterialShaderLibrarySelection.PlanSlice(library, 0, 1);
        Assert.Equal((1, 4, 4), (last.LibraryShaderIndex, last.Offset, last.Size));
        Assert.Equal("SF_Pixel", last.Frequency);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void ResourceIndexCannotEscapeItsMap(int index)
        => Assert.Throws<InvalidDataException>(() => MaterialShaderLibrarySelection.PlanSlice(Library(), 0, index));

    [Fact]
    public void MapRangeAndGroupRangeAreBothChecked()
    {
        Assert.Throws<InvalidDataException>(() => MaterialShaderLibrarySelection.PlanSlice(Library(mapOffset: uint.MaxValue), 0, 0));
        Assert.Throws<InvalidDataException>(() => MaterialShaderLibrarySelection.PlanSlice(Library(groupIndex: 1), 0, 0));
        Assert.Throws<InvalidDataException>(() => MaterialShaderLibrarySelection.PlanSlice(Library(), 1, 0));
    }

    [Fact]
    public void WrongFrequencyCannotPassAsSelectedPixelCode()
        => Assert.Throws<InvalidDataException>(() => MaterialShaderLibrarySelection.PlanSlice(Library(frequency: 0), 0, 0));

    [Theory]
    [InlineData(0u)]
    [InlineData(9u)]
    public void ZeroLengthOrOutOfGroupNeighborIsRejected(uint offset)
        => Assert.Throws<InvalidDataException>(() => MaterialShaderLibrarySelection.PlanSlice(Library(nextOffset: offset), 0, 0));

    [Fact]
    public void NoMatchAndDuplicateMatchesCannotSelectAnArbitraryLibrary()
    {
        Assert.Equal(7, MaterialShaderLibrarySelection.RequireUniqueMap([7]));
        Assert.Throws<InvalidDataException>(() => MaterialShaderLibrarySelection.RequireUniqueMap([]));
        Assert.Throws<InvalidDataException>(() => MaterialShaderLibrarySelection.RequireUniqueMap([0, 1]));
    }

    private static (byte[] Data, JObject Resource) Frozen()
    {
        var data = new byte[800];
        void Array(int offset, int address, int count)
        {
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(offset), ((long)(address - offset) << 24) | 1);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset + 8), count);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset + 12), count);
        }
        Array(56, 512, 1);
        Array(96, 0, 0);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(512), (32L << 24) | 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(544 + 208), 0x313);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(544 + 212), 2);
        return (data, new JObject {
            ["frozen_archive_read_state"] = "complete",
            ["pointer_table"] = new JObject {
                ["Types"] = new JArray("TBasePassPSFNoLightMapPolicy"),
                ["VFTypes"] = new JArray("TGPUSkinVertexFactoryDefault") } });
    }

    [Fact]
    public void SourceUseSiteIsRecoveredFromSavedFrozenBytes()
    {
        var fixture = Frozen();
        var site = Assert.Single(MaterialShaderLibrarySelection.ReadUseSites(fixture.Data, fixture.Resource));
        Assert.Equal("TBasePassPSFNoLightMapPolicy", site.ShaderType);
        Assert.Equal("TGPUSkinVertexFactoryDefault", site.VertexFactory);
        Assert.Equal(2, site.ResourceIndex);
        Assert.Equal(756, site.ResourceIndexOffset);
        Assert.Equal(3u, site.Target & 15);
    }

    [Fact]
    public void SourcePointersCannotEscapeFrozenBytesOrTypeTables()
    {
        var fixture = Frozen();
        Assert.Throws<InvalidDataException>(() => MaterialShaderLibrarySelection.ReadUseSites(fixture.Data[..600], fixture.Resource));
        BinaryPrimitives.WriteUInt64LittleEndian(fixture.Data.AsSpan(544 + 192), 2);
        Assert.Throws<InvalidDataException>(() => MaterialShaderLibrarySelection.ReadUseSites(fixture.Data, fixture.Resource));
    }
}
