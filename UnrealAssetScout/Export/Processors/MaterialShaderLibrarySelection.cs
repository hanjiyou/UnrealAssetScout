using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CUE4Parse.Compression;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Shaders;
using CUE4Parse.UE4.VirtualFileSystem;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace UnrealAssetScout.Export.Processors;

// Uses the already-saved material receipt to select exact library maps and
// shader groups. No Material packages are loaded by this branch.
internal static class MaterialShaderLibrarySelection
{
    internal sealed record UseSite(int ResourceIndex, string ShaderType, string VertexFactory,
        int FrozenOffset, int ResourceIndexOffset, uint Target);
    internal sealed record SlicePlan(int ResourceIndex, int LibraryShaderIndex, int GroupIndex,
        int Offset, int Size, string ShaderHash, string Frequency);
    private sealed record Library(string Path, string Sha256, VfsEntry File, FIoStoreShaderCodeArchive Index);
    private sealed record Target(string Hash, UseSite[] Sites, string[] Materials);

    private static byte[] PinnedFile(JToken reference)
    {
        var path = reference.Value<string>("path") ?? throw new InvalidDataException("Pinned input path is missing.");
        var data = File.ReadAllBytes(path);
        if (MaterialShaderDiagnostic.Hash(data) != reference.Value<string>("sha256"))
            throw new InvalidDataException("Pinned shader input changed: " + path);
        return data;
    }

    private static byte[] OriginalArtifact(string reportPath, JToken reference)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(reportPath))!;
        var relative = reference.Value<string>("path") ?? "";
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (Path.IsPathRooted(relative) || !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Original shader artifact escaped its receipt directory.");
        var data = PinnedFile(new JObject { ["path"] = path, ["sha256"] = reference["sha256"] });
        if (data.Length != reference.Value<int>("size_bytes"))
            throw new InvalidDataException("Original shader artifact size differs.");
        return data;
    }

    private static void Bounds(byte[] data, int offset, int size)
    {
        if (offset < 0 || size < 0 || offset > data.Length - size)
            throw new InvalidDataException("Frozen shader field is outside its saved bytes.");
    }

    private static int Pointer(byte[] data, int offset)
    {
        Bounds(data, offset, 8);
        var packed = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(offset));
        if ((packed & 1) == 0) throw new InvalidDataException("Shader pointer is not frozen.");
        var result = checked(offset + (int)(packed >> 24));
        Bounds(data, result, 1);
        return result;
    }

    private static (int Address, int Count) Array(byte[] data, int offset)
    {
        Bounds(data, offset, 16);
        var count = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 8));
        var maximum = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 12));
        if (count < 0 || count != maximum) throw new InvalidDataException("Frozen shader array count differs.");
        return (count == 0 ? 0 : Pointer(data, offset), count);
    }

    internal static UseSite[] ReadUseSites(byte[] frozen, JObject resource)
    {
        var types = resource["pointer_table"]?["Types"]?.Values<string>().ToArray()
            ?? throw new InvalidDataException("Source shader type table is missing.");
        var factories = resource["pointer_table"]?["VFTypes"]?.Values<string>().ToArray()
            ?? throw new InvalidDataException("Source vertex factory table is missing.");
        if (resource.Value<string>("frozen_archive_read_state") != "complete")
            throw new InvalidDataException("Source frozen archive was not read completely.");
        var maps = new List<int> { 0 };
        var meshes = Array(frozen, 96); // Hash table + four arrays + source minimal FName.
        Bounds(frozen, meshes.Address, checked(meshes.Count * 8));
        for (var index = 0; index < meshes.Count; index++) maps.Add(Pointer(frozen, meshes.Address + index * 8));
        var result = new List<UseSite>();
        foreach (var map in maps)
        {
            var shaders = Array(frozen, map + 56);
            Bounds(frozen, shaders.Address, checked(shaders.Count * 8));
            for (var index = 0; index < shaders.Count; index++)
            {
                var start = Pointer(frozen, shaders.Address + index * 8);
                // CUE's UE5.7 FShader base: bindings(88), parameter map(72),
                // uniform-struct and uniform-parameter arrays(16 each).
                const int typeOffset = 88 + 72 + 16 + 16;
                Bounds(frozen, start + typeOffset, 24);
                var type = BinaryPrimitives.ReadUInt64LittleEndian(frozen.AsSpan(start + typeOffset)) >> 1;
                var factory = BinaryPrimitives.ReadUInt64LittleEndian(frozen.AsSpan(start + typeOffset + 8)) >> 1;
                if (type >= (ulong)types.Length || factory >= (ulong)factories.Length)
                    throw new InvalidDataException("Frozen shader type/factory pointer is outside its original table.");
                var target = BinaryPrimitives.ReadUInt32LittleEndian(frozen.AsSpan(start + typeOffset + 16));
                var codeIndex = BinaryPrimitives.ReadInt32LittleEndian(frozen.AsSpan(start + typeOffset + 20));
                if (codeIndex < 0) throw new InvalidDataException("Negative source shader resource index.");
                result.Add(new UseSite(codeIndex, types[type]!, factories[factory]!, start, start + typeOffset + 20, target));
            }
        }
        return result.ToArray();
    }

    private static Target[] ReadTargets(string[] sources, JObject request, out JObject original)
    {
        var reference = request["source_report"] ?? throw new InvalidDataException("Original material report must be pinned.");
        original = JObject.Parse(System.Text.Encoding.UTF8.GetString(PinnedFile(reference)));
        if (original.Value<string>("schema") != "uas.original_material_shader_diagnostic.v1" || original.Value<int>("errors") != 0)
            throw new InvalidDataException("Original Material receipt is incomplete.");
        var rows = original["rows"]!.Cast<JObject>().ToArray();
        if (!sources.OrderBy(x => x).SequenceEqual(rows.Select(x => x.Value<string>("source_object")!).OrderBy(x => x), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Library request expands or changes the original Material selection.");
        var platform = request.Value<string>("platform") ?? throw new InvalidDataException("Source shader platform is required.");
        var result = new List<Target>();
        foreach (var target in (JArray?)request["targets"] ?? throw new InvalidDataException("Exact shader map targets are required."))
        {
            var hash = target.Value<string>("resource_hash")?.ToUpperInvariant() ?? "";
            if (hash.Length != 40 || hash.Any(c => !Uri.IsHexDigit(c)) || result.Any(x => x.Hash == hash))
                throw new InvalidDataException("Shader map hashes must be exact, unique SHA1 identities.");
            var desired = ((JArray?)target["shaders"] ?? throw new InvalidDataException("Exact shader use sites are required.")).Cast<JObject>().ToArray();
            if (desired.Length == 0 || desired.Select(x => x.Value<int>("resource_index")).Distinct().Count() != desired.Length)
                throw new InvalidDataException("Shader use-site selection is empty or duplicated.");
            var found = new List<string>();
            UseSite[]? selected = null;
            foreach (var row in rows)
            foreach (var resource in row["resources"]!.Cast<JObject>().Where(x => x.Value<string>("shader_platform") == platform && x.Value<string>("shared_resource_hash") == hash))
            {
                if (resource.Value<string>("read_state") != "complete" || resource.Value<string>("code_storage") != "shared_library")
                    throw new InvalidDataException("Selected source resource is not a complete shared map.");
                var frozen = OriginalArtifact(reference.Value<string>("path")!, resource["frozen_object"]!);
                var sites = ReadUseSites(frozen, resource);
                var current = desired.Select(value => sites.Single(site =>
                    site.ResourceIndex == value.Value<int>("resource_index") && site.ShaderType == value.Value<string>("shader_type") &&
                    site.VertexFactory == value.Value<string>("vertex_factory") && (site.Target & 15) == (uint)EShaderFrequency.SF_Pixel)).ToArray();
                if (selected is not null && !selected.Select(x => (x.ResourceIndex, x.ShaderType, x.VertexFactory)).SequenceEqual(current.Select(x => (x.ResourceIndex, x.ShaderType, x.VertexFactory))))
                    throw new InvalidDataException("Shared map use sites differ between original Materials.");
                selected = current;
                found.Add(row.Value<string>("source_object")!);
            }
            if (selected is null) throw new InvalidDataException("Shader map is not in the pinned original Material receipt.");
            result.Add(new Target(hash, selected, found.ToArray()));
        }
        if (result.Count == 0) throw new InvalidDataException("No shader maps selected.");
        return result.ToArray();
    }

    internal static SlicePlan PlanSlice(FIoStoreShaderCodeArchive library, int mapIndex, int resourceIndex)
    {
        if ((uint)mapIndex >= library.ShaderMapEntries.Length) throw new InvalidDataException("Shader map index is outside library.");
        var map = library.ShaderMapEntries[mapIndex];
        if (resourceIndex < 0 || (uint)resourceIndex >= map.NumShaders ||
            (ulong)map.ShaderIndicesOffset + map.NumShaders > (ulong)library.ShaderIndices.Length)
            throw new InvalidDataException("Material ResourceIndex is outside its library map.");
        var shaderIndex = checked((int)library.ShaderIndices[checked((int)map.ShaderIndicesOffset + resourceIndex)]);
        if ((uint)shaderIndex >= library.ShaderEntries.Length || (uint)shaderIndex >= library.ShaderHashes.Length)
            throw new InvalidDataException("Library shader index is outside its entries/hash table.");
        var shader = library.ShaderEntries[shaderIndex];
        if (shader.Frequency != EShaderFrequency.SF_Pixel) throw new InvalidDataException("Selected shader frequency is not Pixel.");
        var groupIndex = checked((int)shader.ShaderGroupIndex);
        if ((uint)groupIndex >= library.ShaderGroupEntries.Length || (uint)groupIndex >= library.ShaderGroupIoHashes.Length)
            throw new InvalidDataException("Shader group index is outside library.");
        var group = library.ShaderGroupEntries[groupIndex];
        if ((ulong)group.ShaderIndicesOffset + group.NumShaders > (ulong)library.ShaderIndices.Length)
            throw new InvalidDataException("Shader group member range is outside library.");
        var members = library.ShaderIndices.Skip(checked((int)group.ShaderIndicesOffset)).Take(checked((int)group.NumShaders)).ToArray();
        if (members.Count(x => x == shaderIndex) != 1) throw new InvalidDataException("Shader must occur once in its group.");
        uint previousOffset = 0;
        for (var memberIndex = 0; memberIndex < members.Length; memberIndex++)
        {
            var member = members[memberIndex];
            if (member >= library.ShaderEntries.Length || library.ShaderEntries[member].ShaderGroupIndex != groupIndex)
                throw new InvalidDataException("Shader group member belongs to another group.");
            var memberOffset = library.ShaderEntries[member].UncompressedOffsetInGroup;
            if (memberOffset >= group.UncompressedSize || (memberIndex > 0 && memberOffset <= previousOffset))
                throw new InvalidDataException("Shader group offsets are not strictly ordered inside its bytes.");
            previousOffset = memberOffset;
        }
        var offset = checked((int)shader.UncompressedOffsetInGroup);
        var ordinal = System.Array.IndexOf(members, (uint)shaderIndex);
        var end = group.UncompressedSize;
        if (ordinal + 1 < members.Length)
        {
            var next = members[ordinal + 1];
            if (next >= library.ShaderEntries.Length || library.ShaderEntries[next].ShaderGroupIndex != groupIndex)
                throw new InvalidDataException("Next shader belongs to another group.");
            end = library.ShaderEntries[next].UncompressedOffsetInGroup;
        }
        if (offset < 0 || end <= offset || end > group.UncompressedSize)
            throw new InvalidDataException("Shader slice boundaries are invalid.");
        return new SlicePlan(resourceIndex, shaderIndex, groupIndex, offset, checked((int)end - offset),
            library.ShaderHashes[shaderIndex].ToString(), shader.Frequency.ToString());
    }

    internal static int RequireUniqueMap(int[] matchingIndices)
    {
        if (matchingIndices.Length != 1) throw new InvalidDataException("Selected map must match exactly one candidate library entry.");
        return matchingIndices[0];
    }

    private static string ChunkHex(FIoChunkId id) => JsonConvert.SerializeObject(id).Trim('"');

    internal static int Write(AbstractVfsFileProvider provider, string[] sources, string selectionPath, JObject request,
        string outputDir, string reportName)
    {
        if (request.Value<string>("operation") != "extract_selected_pixel_shaders")
            throw new InvalidDataException("Unsupported shader-library diagnostic operation.");
        var targets = ReadTargets(sources, request, out var original);
        var inventory = System.Text.Encoding.UTF8.GetString(PinnedFile(request["library_inventory"]!));
        var inventoryPaths = inventory.Split('\n').Select(line => line.Trim()).ToHashSet(StringComparer.Ordinal);
        var paths = request["library_paths"]?.Values<string>().ToArray() ?? [];
        if (paths.Length == 0 || paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length ||
            paths.Any(path => path is null || !inventoryPaths.Contains(path) || !path.EndsWith(".ushaderbytecode", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Library candidate paths must be exact unique entries in the pinned original inventory.");
        var reportPath = Path.Combine(outputDir, reportName);
        if (File.Exists(reportPath)) throw new IOException("Existing library diagnostic output is immutable.");
        Directory.CreateDirectory(outputDir);
        var observed = new List<object>();
        var maps = new List<object>();
        var mapMatches = new List<object>();
        var groups = new Dictionary<string, (byte[] Bytes, object Evidence)>();
        var groupReads = new List<Dictionary<string, object?>>();
        string? error = null;
        string? errorType = null;
        try
        {
            var libraries = new List<Library>();
            foreach (var path in paths)
            {
                if (!provider.Files.TryGetValue(path!, out var file) || file is not VfsEntry vfs)
                    throw new InvalidDataException("Selected library index is not a mounted container entry: " + path);
                var bytes = file.Read();
                var sha = MaterialShaderDiagnostic.Hash(bytes);
                if (bytes.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 1)
                {
                    observed.Add(new { path, sha256 = sha, size_bytes = bytes.Length, index_read_state = "unsupported_header",
                        prefix = MaterialShaderDiagnostic.WriteArtifact(outputDir,
                            "indexes/library_" + libraries.Count + ".unsupported_prefix.bin", bytes.Take(64).ToArray()) });
                    throw new InvalidDataException("Selected library does not have an IoStore metadata-only header.");
                }
                var indexEvidence = MaterialShaderDiagnostic.WriteArtifact(outputDir,
                    "indexes/library_" + libraries.Count + ".index.bin", bytes);
                var observation = new Dictionary<string, object?> { ["path"] = path, ["sha256"] = sha,
                    ["size_bytes"] = bytes.Length, ["library_chunk_id"] = vfs is FIoStoreEntry io ? ChunkHex(io.ChunkId) : null,
                    ["container"] = vfs.Vfs.Path, ["read_order"] = vfs.Vfs.ReadOrder,
                    ["entry_type"] = vfs.GetType().FullName,
                    ["index_source"] = indexEvidence, ["index_read_state"] = "reading" };
                observed.Add(observation);
                using var archive = new FByteArchive(path!, bytes, provider.Versions);
                var parsed = new FShaderCodeArchive(archive);
                if (parsed.SerializedShaders is not FIoStoreShaderCodeArchive index || archive.Position != archive.Length)
                    throw new InvalidDataException("Library index is unsupported or has unread trailing bytes: " + path);
                libraries.Add(new Library(path!, sha, vfs, index));
                observation["shader_map_count"] = index.ShaderMapEntries.Length;
                observation["shader_count"] = index.ShaderEntries.Length;
                observation["group_count"] = index.ShaderGroupEntries.Length;
                observation["index_read_state"] = "complete";
            }
            foreach (var target in targets)
            {
                var matches = libraries.SelectMany(library => library.Index.ShaderMapHashes.Select((hash, index) =>
                    (library, index, hash: hash.ToString()))).Where(x => x.hash == target.Hash).ToArray();
                mapMatches.Add(new { resource_hash = target.Hash, matches = matches.Select(value => new {
                    library = value.library.Path, library_sha256 = value.library.Sha256, map_index = value.index,
                    map_shader_count = value.library.Index.ShaderMapEntries[value.index].NumShaders }).ToArray() });
                var match = matches[RequireUniqueMap(Enumerable.Range(0, matches.Length).ToArray())];
                var library = match.library;
                var selected = new List<object>();
                maps.Add(new { resource_hash = target.Hash, source_materials = target.Materials,
                    library = library.Path, library_sha256 = library.Sha256, library_map_index = match.index,
                    map_shader_indices_offset = library.Index.ShaderMapEntries[match.index].ShaderIndicesOffset,
                    map_shader_count = library.Index.ShaderMapEntries[match.index].NumShaders, shaders = selected });
                foreach (var site in target.Sites)
                {
                    var slice = PlanSlice(library.Index, match.index, site.ResourceIndex);
                    var group = library.Index.ShaderGroupEntries[slice.GroupIndex];
                    var chunk = library.Index.ShaderGroupIoHashes[slice.GroupIndex];
                    var chunkHex = ChunkHex(chunk);
                    if (!groups.TryGetValue(chunkHex, out var saved))
                    {
                        var candidates = provider.MountedVfs.OfType<IoStoreReader>().Where(reader => reader.DoesChunkExist(chunk)).ToArray();
                        if (candidates.Length == 0) throw new InvalidDataException("Selected shader group chunk is not mounted: " + chunkHex);
                        var highest = candidates.Max(reader => reader.ReadOrder);
                        var highestReaders = candidates.Where(reader => reader.ReadOrder == highest).ToArray();
                        var preferred = library.File.Vfs as IoStoreReader;
                        var reader = preferred is not null && highestReaders.Contains(preferred) ? preferred :
                            highestReaders.Length == 1 ? highestReaders[0] : throw new InvalidDataException("Selected shader group container is ambiguous: " + chunkHex);
                        var evidence = new Dictionary<string, object?> { ["chunk_id"] = chunkHex,
                            ["group_index"] = slice.GroupIndex, ["container"] = reader.Path, ["read_order"] = reader.ReadOrder,
                            ["compressed_size"] = group.CompressedSize, ["uncompressed_size"] = group.UncompressedSize,
                            ["member_shader_indices_offset"] = group.ShaderIndicesOffset, ["member_shader_count"] = group.NumShaders,
                            ["status"] = "reading" };
                        groupReads.Add(evidence);
                        var compressed = reader.Read(chunk);
                        evidence["compressed"] = MaterialShaderDiagnostic.WriteArtifact(outputDir, "groups/" + chunkHex + ".compressed.bin", compressed);
                        if (compressed.Length != group.CompressedSize) throw new InvalidDataException("Shader group source size differs from index.");
                        var unpacked = new byte[checked((int)group.UncompressedSize)];
                        if (group.CompressedSize == group.UncompressedSize) compressed.CopyTo(unpacked, 0);
                        else
                        {
                            var oodle = OodleHelper.Instance ?? throw new InvalidDataException("Shader group Oodle decoder is not initialized.");
                            var size = oodle.Decompress(compressed, unpacked);
                            if (size != unpacked.Length) throw new InvalidDataException("Shader group decompressed size differs from index.");
                        }
                        evidence["uncompressed"] = MaterialShaderDiagnostic.WriteArtifact(outputDir, "groups/" + chunkHex + ".uncompressed.bin", unpacked);
                        evidence["status"] = "complete";
                        saved = (unpacked, evidence);
                        groups.Add(chunkHex, saved);
                    }
                    if (saved.Bytes.Length != group.UncompressedSize)
                        throw new InvalidDataException("Shared group chunk has inconsistent uncompressed metadata.");
                    Bounds(saved.Bytes, slice.Offset, slice.Size);
                    var code = saved.Bytes.AsSpan(slice.Offset, slice.Size).ToArray();
                    selected.Add(new { source_use_site = site, slice,
                        library_map_index = match.index,
                        library_shader_indices_slot = checked((int)library.Index.ShaderMapEntries[match.index].ShaderIndicesOffset + site.ResourceIndex),
                        group_chunk_id = chunkHex,
                        code = MaterialShaderDiagnostic.WriteArtifact(outputDir,
                            "shaders/" + target.Hash + "/resource_" + site.ResourceIndex + ".shader.bin", code),
                        stored_shader_hash_validation = "Library output hash retained; UE optional-data hashing domain is not assumed equal to SHA1 of the whole saved blob" });
                }
            }
        }
        catch (Exception exception)
        {
            error = exception.Message;
            errorType = exception.GetType().FullName;
            foreach (var group in groupReads.Where(value => Equals(value["status"], "reading")))
                group["status"] = "partial_or_failed";
            foreach (var library in observed.OfType<Dictionary<string, object?>>().Where(value => Equals(value["index_read_state"], "reading")))
                library["index_read_state"] = "partial_or_failed";
        }
        var report = new { schema = "uas.selected_material_shader_library.v1", diagnostic_only = true,
            selection = selectionPath, selection_sha256 = MaterialShaderDiagnostic.Hash(File.ReadAllBytes(selectionPath)),
            source_report = request["source_report"], library_inventory = request["library_inventory"],
            selected_sources = sources, candidate_library_paths = paths,
            material_uniform_defaults = original["rows"]!.Select(row => new { source_object = row.Value<string>("source_object"),
                defaults = row["resources"]![0]!["uniform_expression_set"]!["UniformNumericParameters"] }),
            libraries = observed, map_matches = mapMatches, maps, groups = groupReads,
            status = error is null ? "complete" : "partial_or_failed", error_type = errorType, error,
            whole_library_gpu_code_exported = false, source_material_packages_reloaded = false,
            ue_assets_written = false, material_formula_recovered = false };
        MaterialShaderDiagnostic.WriteNew(reportPath, JsonConvert.SerializeObject(report, Formatting.Indented));
        Console.Error.WriteLine($"MATERIAL_SHADER_LIBRARY saved={reportPath} maps={maps.Count} groups={groups.Count} status={(error is null ? "complete" : "partial_or_failed")}");
        return error is null ? 0 : 2;
    }
}
