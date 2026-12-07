using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.MappingsProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Objects.Unversioned;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnrealAssetScout.Package;

namespace UnrealAssetScout.Export.Processors;

// A bounded original-data diagnostic. It bypasses incremental export and never
// infers a Material graph or attribute connection from uniform buffer contents.
internal static class MaterialShaderDiagnostic
{
    internal static (string[] Sources, string ReportName) ReadSelection(string path)
    {
        var value = JObject.Parse(File.ReadAllText(path));
        if (value.Value<string>("schema") != "uas.material_shader_diagnostic.selection.v1" ||
            value["source_objects"] is not JArray sources)
            throw new InvalidDataException("Material shader diagnostic requires its explicit source_objects selection schema.");
        var selected = sources.Select(source => source.Type == JTokenType.String ? source.Value<string>()! : "").ToArray();
        if (selected.Length == 0 || selected.Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Length ||
            selected.Any(source => !source.StartsWith("/Game/", StringComparison.Ordinal) ||
                source[6..].Split('/').Any(part => part.Length == 0 || part.IndexOfAny(['.', '\\', ':', '*', '?', '\0']) >= 0)))
            throw new InvalidDataException("Material shader diagnostic requires nonempty, unique exact /Game/ package paths.");
        var report = value.Value<string>("report_name") ?? "material_shader_diagnostic.json";
        if (Path.GetFileName(report) != report || !report.EndsWith(".json", StringComparison.Ordinal))
            throw new InvalidDataException("Material shader diagnostic report name must be a plain JSON filename.");
        ReadPropertyCapture(value);
        return (selected, report);
    }

    internal static bool ReadPropertyCapture(JObject selection)
    {
        var flag = selection["capture_material_properties"];
        if (flag is not null && flag.Type != JTokenType.Boolean)
            throw new InvalidDataException("Material property capture must be an explicit boolean.");
        var enabled = flag?.Value<bool>() == true;
        if (enabled && selection["shader_library_request"] is not null)
            throw new InvalidDataException("Material property capture cannot read a shader-library request.");
        if (enabled && !selection.Properties().Select(p=>p.Name).Order().SequenceEqual(
                new[] { "capture_material_properties", "report_name", "schema", "source_objects", "source_report" }))
            throw new InvalidDataException("Material property capture rejects unknown or mixed selection settings.");
        if (enabled && (selection["source_report"] is not JObject reference ||
                reference.Properties().Select(p => p.Name).Order().SequenceEqual(new[] { "path", "sha256" }) is false ||
                reference["path"]?.Type != JTokenType.String || reference.Value<string>("path") is not { Length: > 0 } ||
                reference["sha256"]?.Type != JTokenType.String || reference.Value<string>("sha256") is not { Length: 64 } sha ||
                sha.Any(c=>!Uri.IsHexDigit(c))))
            throw new InvalidDataException("Material property capture requires the exact original diagnostic report reference.");
        if (!enabled && selection["source_report"] is not null)
            throw new InvalidDataException("Source report input is only valid for explicitly enabled Material property capture.");
        return enabled;
    }

    internal static int Write(AbstractVfsFileProvider provider, string selectionPath, string outputDir)
    {
        var (sources, reportName) = ReadSelection(selectionPath);
        var selection = JObject.Parse(File.ReadAllText(selectionPath));
        var captureProperties = ReadPropertyCapture(selection);
        var request = selection["shader_library_request"] as JObject;
        if (request is not null)
            return MaterialShaderLibrarySelection.Write(provider, sources, selectionPath, request, outputDir, reportName);
        if (!provider.ReadShaderMaps)
            throw new InvalidOperationException("Material shader diagnostic requires explicitly enabled shader-map reading.");
        var reportPath = Path.Combine(outputDir, reportName);
        if (File.Exists(reportPath))
            throw new IOException("Existing material diagnostic output is immutable; preserve its original operation.");
        Directory.CreateDirectory(outputDir);
        var rows = new List<Dictionary<string, object?>>();
        var expectedPackages = captureProperties ? ReadCaptureSourceReport(selection, sources) : null;
        var clock = Stopwatch.StartNew();
        foreach (var source in sources)
        {
            var row = new Dictionary<string, object?> { ["source_object"] = source };
            try
            {
                if (!provider.TryGetGameFile(source + ".uasset", out var file))
                    throw new FileNotFoundException("Selected original Material package is not mounted", source);
                row["mounted_package_path"] = file.Path;
                row["mounted_file_type"] = file.GetType().FullName;
                row["mounted_file_size"] = file.Size;
                byte[]? packageBytes = null;
                VersionContainer? packageVersions = null;
                using (var raw = file.CreateReader())
                {
                    if (raw.Length > int.MaxValue) throw new InvalidDataException("Material package exceeds diagnostic byte range.");
                    var bytes = raw.ReadBytes((int)raw.Length);
                    row["source_package_sha256"] = Hash(bytes);
                    if (captureProperties)
                    {
                        if (expectedPackages![source] != (string) row["source_package_sha256"]!)
                            throw new InvalidDataException("Material raw package differs from the exact original diagnostic input.");
                        packageBytes = bytes;
                        packageVersions = raw.Versions;
                        row["raw_package"] = WriteArtifact(outputDir, "materials/" + source[6..] + "/source.uasset", bytes);
                    }
                }
                var context = PackageLoadSupport.PreparePackageForExport(provider, file, false);
                if (context.Package is null) throw new InvalidDataException("Selected original Material package could not be loaded.");
                var exports = context.Package.GetExports().ToArray();
                row["export_types"] = exports.Select(export => new { name = export.Name, type = export.GetType().FullName }).ToArray();
                var materials = exports.OfType<UMaterial>().ToArray();
                if (materials.Length != 1 ||
                    !materials[0].GetPathName().StartsWith(source + ".", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Selected package does not contain exactly its original Material (MI is not accepted).");
                var material = materials[0];
                row["material_type"] = material.GetType().FullName;
                if (captureProperties)
                    row["property_capture"] = CaptureMaterialProperties(context.Package as IoPackage, material,
                        packageBytes!, packageVersions!, outputDir, "materials/" + source[6..]);
                if (!captureProperties) row["cached_expression_data"] = SafeToken(material.CachedExpressionData);
                row["shader_read"] = JObject.FromObject(material.ShaderReadDiagnostic);
                row["status"] = material.ShaderReadDiagnostic.State;
                row["loaded_resource_count"] = material.LoadedMaterialResources.Count;
                if (!captureProperties)
                {
                    if (material.ShaderReadDiagnostic.SerializedShaderRange is { } sourceRange)
                        row["serialized_shader_range"] = WriteArtifact(outputDir, "materials/" + source[6..] + "/shader_range.bin", sourceRange);
                    row["resources"] = material.ShaderReadDiagnostic.AttemptedResources.Select((resource, index) =>
                        SummarizeResource(resource, outputDir, "materials/" + source[6..] + "/resource_" + index)).ToArray();
                }
                row["output_binding_status"] = "unresolved: uniform/preshader buffer offsets do not identify BaseColor/Opacity use sites";
                var representationFailed = JObject.FromObject(row).DescendantsAndSelf().OfType<JObject>()
                    .Any(value => value.Value<bool?>("serialization_failed") is true);
                row["diagnostic_representation_complete"] = !representationFailed;
                if (representationFailed) row["status"] = "partial_or_failed";
            }
            catch (Exception error)
            {
                row["status"] = "partial_or_failed";
                row["error_type"] = error.GetType().FullName;
                row["error"] = error.Message;
            }
            rows.Add(row);
            Console.Error.WriteLine($"MATERIAL_SHADER_DIAGNOSTIC {rows.Count}/{sources.Length} status={row["status"]} source={source}");
        }
        var errors = rows.Count(row => !IsCompleteState((string?)row["status"]));
        var report = new
        {
            schema = "uas.original_material_shader_diagnostic.v1", diagnostic_only = true,
            selection = Path.GetFullPath(selectionPath), selection_sha256 = Hash(File.ReadAllBytes(selectionPath)),
            selected_count = sources.Length, elapsed_seconds = clock.Elapsed.TotalSeconds, errors,
            source_packages_rewritten = false, ue_assets_written = false,
            original_graph_recovered = false, material_output_bindings_recovered = false,
            offset_basis = "FAssetArchive logical positions; add shader_read.ArchiveAbsoluteOffset for absolute export positions; frozen content offsets are separate",
            rows
        };
        var serializedReport = JObject.FromObject(report);
        if (captureProperties)
        {
            serializedReport["capture_material_properties"] = true;
            serializedReport["capture_source_report"] = selection["source_report"]!.DeepClone();
        }
        WriteNew(reportPath, serializedReport.ToString(Formatting.Indented));
        Console.Error.WriteLine($"MATERIAL_SHADER_DIAGNOSTIC saved={reportPath} errors={errors}");
        return errors == 0 ? 0 : 2;
    }

    internal static bool IsCompleteState(string? state) => state is "complete_zero" or "complete_n";

    internal static Dictionary<string,string> ReadCaptureSourceReport(JObject selection, string[] sources)
    {
        var reference = (JObject) selection["source_report"]!;
        var original = File.ReadAllBytes(reference.Value<string>("path")!);
        if (Hash(original) != reference.Value<string>("sha256"))
            throw new InvalidDataException("Original material diagnostic report identity changed.");
        var previous = JObject.Parse(System.Text.Encoding.UTF8.GetString(original));
        if (previous.Value<string>("schema") != "uas.original_material_shader_diagnostic.v1" ||
            previous.Value<int?>("errors") != 0 || previous["rows"] is not JArray previousRows ||
            previousRows.Any(r => !IsCompleteState(r.Value<string>("status"))))
            throw new InvalidDataException("Material property capture requires a complete original source report.");
        var expected = previousRows.ToDictionary(r => r.Value<string>("source_object")!,
            r => r.Value<string>("source_package_sha256")!, StringComparer.OrdinalIgnoreCase);
        if (!sources.Order(StringComparer.Ordinal).SequenceEqual(expected.Keys.Order(StringComparer.Ordinal)) ||
            expected.Values.Any(sha=>sha is not { Length:64 } || sha.Any(c=>!Uri.IsHexDigit(c))))
            throw new InvalidDataException("Material property capture must preserve the exact original material selection and hashes.");
        return expected;
    }

    private static JObject CaptureMaterialProperties(IoPackage? package, UMaterial material, byte[] bytes,
        VersionContainer versions, string outputDir, string stem)
    {
        if (package is null || versions.Game < EGame.GAME_UE5_3 ||
            !package.HasFlags(CUE4Parse.UE4.Objects.UObject.EPackageFlags.PKG_UnversionedProperties))
            throw new InvalidDataException("Property capture requires an unversioned UE5.3+ IoStore Material.");
        using var archive = new FByteArchive("MaterialPropertyCapture", bytes, versions);
        var summary = new FZenPackageSummary(archive);
        var exportIndex = Array.FindIndex(package.ExportsLazy, item => ReferenceEquals(item.Value, material));
        if (exportIndex < 0 || package.Summary.ExportOffset != summary.ExportMapOffset)
            throw new InvalidDataException("Property capture cannot prove the original export-map identity.");
        var export = package.ExportMap[exportIndex];
        var shader = material.ShaderReadDiagnostic;
        var (start, end, shaderStart, prefix) = PropertyPrefix(bytes, summary.HeaderSize, summary.CookedHeaderSize,
            export.CookedSerialOffset, export.CookedSerialSize, shader);
        if (package.Mappings?.Types.TryGetValue(material.ExportType, out var mappings) != true)
            throw new InvalidDataException("Property capture requires the actual Material mapping.");
        var header = CaptureUnversionedProperties(prefix, material.Properties, mappings!, start);
        header["prefix"] = JToken.FromObject(WriteArtifact(outputDir, stem + "/property_prefix.bin", prefix));
        header["export_index"] = exportIndex;
        header["export_map_offset"] = summary.ExportMapOffset;
        header["export_map_entry_size"] = FExportMapEntry.Size;
        header["zen_header_size"] = summary.HeaderSize;
        header["cooked_header_size"] = summary.CookedHeaderSize;
        header["export_cooked_serial_offset"] = export.CookedSerialOffset;
        header["export_size"] = export.CookedSerialSize;
        header["export_start_package_offset"] = start;
        header["export_end_package_offset"] = end;
        header["shader_start_package_offset"] = shaderStart;
        header["shader_tail_bytes_equal"] = true;
        header["class_reference"] = CaptureObjectReference(export.ClassIndex, material.Class, package);
        header["super_reference"] = CaptureObjectReference(export.SuperIndex, material.Super, package);
        header["template_reference"] = CaptureObjectReference(export.TemplateIndex, material.Template, package);
        header["default_values_captured"] = false;
        header["offset_basis"] = "decompressed source.uasset file bytes; Zen HeaderSize + ExportMap.CookedSerialOffset";
        return header;
    }

    internal static JObject CaptureObjectReference(FPackageObjectIndex index, ResolvedObject? existing, IPackage? owner)
    {
        // Use only existing script/same-package metadata. In particular, neither
        // Object.Value nor Outer/Class/Super resolution may load another package.
        var eligible = index.IsScriptImport || index.IsExport && ReferenceEquals(existing?.Package,owner);
        return JObject.FromObject(new {
            raw_type_and_id_hex=index.TypeAndId.ToString("x16"), type=index.Type.ToString(), value=index.Value,
            is_null=index.IsNull, resolved_name=eligible ? existing?.Name.Text : null,
            resolution_status=index.IsNull ? "null_index" : eligible && existing is not null ?
                "existing_script_or_same_package_name_only" : "unresolved_not_followed",
            object_loaded_for_capture=false, default_value_proven=false
        });
    }

    internal static (long Start, long End, long ShaderStart, byte[] Prefix) PropertyPrefix(byte[] bytes,
        uint headerSize, uint cookedHeaderSize, ulong serialOffset, ulong serialSize, FMaterialShaderReadDiagnostic shader)
    {
        var start = checked((long)headerSize + (long)serialOffset);
        var end = checked(start + (long)serialSize);
        if (shader.StartOffset is not long shaderStart || shader.ExpectedMaterialEndOffset != end ||
            shader.ArchiveAbsoluteOffset != checked((int)cookedHeaderSize - (int)headerSize) ||
            shader.SerializedShaderRange is not { } shaderRange || start < 0 || shaderStart < start || end > bytes.Length ||
            shaderStart > end ||
            !bytes.AsSpan(checked((int)shaderStart), checked((int)(end-shaderStart))).SequenceEqual(shaderRange))
            throw new InvalidDataException("Property-prefix bounds lack an exact original shader-tail byte witness.");
        var prefix = bytes.AsSpan(checked((int)start),checked((int)(shaderStart-start))).ToArray();
        return (start,end,shaderStart,prefix);
    }

    internal static JObject CaptureUnversionedProperties(byte[] prefix, IReadOnlyList<FPropertyTag> tags,
        Struct mappings, long packageOffset)
    {
        using var archive = new FByteArchive("MaterialPropertyPrefix", prefix);
        var header = new FUnversionedHeader(archive);
        var valueOffset = archive.Position;
        var rows = new JArray();
        var captured = new HashSet<int>();
        var tagIndex = 0;
        var masks = new Dictionary<int,int?>();
        var schemaIndex=0;var maskIndex=0;
        foreach(var fragment in header.Fragments)
        {
            schemaIndex+=fragment.SkipNum;
            for(var count=0;count<fragment.ValueNum;count++)
                masks.Add(schemaIndex++,fragment.HasAnyZeroes ? maskIndex++ : null);
        }
        if (maskIndex!=header.ZeroMask.Length)
            throw new InvalidDataException("Unversioned mask length does not match its actual fragments.");
        if (header.HasValues)
        {
            using var iterator = new FIterator(header);
            do
            {
                var (index, nonzero) = iterator.Current;
                if (!mappings.TryGetValue(index, out var info) || tagIndex >= tags.Count)
                    throw new InvalidDataException("Unversioned header has an unmapped or missing actual property tag.");
                var tag = tags[tagIndex++];
                if (tag.Name.Text != info.Name || tag.PropertyType.Text != info.MappingType.Type ||
                    tag.ArrayIndex != info.Index || tag.Tag is null || tag.Size < 0 || !nonzero && tag.Size != 0 ||
                    valueOffset + tag.Size > prefix.Length || !captured.Add(index))
                    throw new InvalidDataException("Actual property tags do not match the original header/mapping ranges.");
                rows.Add(JObject.FromObject(new {
                    schema_index=index, name=tag.Name.Text, property_type=tag.PropertyType.Text,
                    zero_mask_index=masks[index],
                    array_index=tag.ArrayIndex, array_size=tag.ArraySize, serialized_size=tag.Size,
                    serialized_state=nonzero ? "serialized_value" : "zero_mask",
                    package_offset=packageOffset+valueOffset, value=SafeToken(tag.Tag.GenericValue),
                    tag_type=tag.Tag.GetType().FullName, tag_data=SafeToken(tag.TagData),
                    property_tag_flags=tag.PropertyTagFlags.ToString(), default_value_proven=false
                }));
                valueOffset += tag.Size;
            } while(iterator.MoveNext());
        }
        if (tagIndex != tags.Count)
            throw new InvalidDataException("Actual property tags contain values absent from the unversioned header.");
        var schema = new JArray();
        for(var index=0;index<mappings.CountProperties(true);index++)
            if (mappings.TryGetValue(index,out var info))
                schema.Add(JObject.FromObject(new { schema_index=index, name=info.Name,
                    property_type=info.MappingType.Type, array_index=info.Index, array_size=info.ArraySize,
                    enum_name=info.MappingType.EnumName, serialized_state=captured.Contains(index) ? "present" : "absent",
                    default_value_proven=false }));
        return JObject.FromObject(new {
            schema="uas.material_property_capture.v1", status="complete", material_class=mappings.Name,
            fragments=header.Fragments, zero_mask=header.ZeroMask.Cast<bool>().ToArray(),
            header_size_bytes=archive.Position, header_sha256=Hash(prefix.AsSpan(0,(int)archive.Position).ToArray()),
            generic_properties_end_package_offset=packageOffset+valueOffset,
            remaining_prefix_bytes=prefix.Length-valueOffset, properties=rows, schema_fields=schema,
            defaults_inferred=false, missing_properties_are_cdo_values=false
        });
    }

    internal static Dictionary<string, object?> SummarizeResource(FMaterialResource resource, string outputDir, string stem)
    {
        var map = resource.LoadedShaderMap;
        var content = map?.Content as FMaterialShaderMapContent;
        var uniforms = content?.MaterialCompilationOutput?.UniformExpressionSet;
        var result = new Dictionary<string, object?>
        {
            ["resource_type"] = resource.GetType().FullName,
            ["read_state"] = resource.ReadState,
            ["read_start_offset"] = resource.ReadStartOffset,
            ["read_end_offset"] = resource.ReadEndOffset,
            ["cooked"] = resource.WasCooked,
            ["valid_shader_map"] = resource.WasShaderMapValid,
            ["shader_map_id"] = map?.ShaderMapIdReadState == "complete" ? SafeToken(map.ShaderMapId) : null,
            ["shader_map_id_read_state"] = map?.ShaderMapIdReadState,
            ["code_storage"] = map?.CodeStorageShared switch { true => "shared_library", false => "inline", _ => "not_read" },
            ["share_code_flag_offset"] = map?.ShareCodeFlagOffset,
            ["shared_resource_hash"] = map?.ResourceHash?.ToString(),
            ["inline_resource_hash"] = map?.Code?.ResourceHash.ToString(),
            ["shader_platform"] = map?.CodeStorageShared is null ? null : map.ShaderPlatform.ToString(),
            ["shader_content_hash"] = content?.ShaderContentHash.ToString(),
            ["uniform_expression_set"] = SafeToken(uniforms),
            ["uniform_parse_status"] = uniforms is null ? "not_available" :
                map?.FrozenContentReadState == "complete" ? "parsed_container_not_output_binding" : "partial_container",
            ["frozen_content_read_state"] = map?.FrozenContentReadState,
            ["frozen_archive_read_state"] = map?.FrozenArchiveReadState,
            ["frozen_content_read_offset"] = map?.FrozenContentReadOffset
        };
        if (map?.FrozenArchive is { } frozen)
        {
            result["frozen_object"] = WriteArtifact(outputDir, stem + ".frozen.bin", frozen.FrozenObject);
            result["frozen_metadata"] = SafeToken(frozen);
            result["pointer_table"] = SafeToken(map.PointerTable);
        }
        if (uniforms?.UniformPreshaderData?.Data is { } preshader)
        {
            result["preshader_raw"] = WriteArtifact(outputDir, stem + ".preshader.bin", preshader);
            result["preshader_interpretation_status"] = "raw_preserved; opcode semantics and material output use sites not inferred";
        }
        return result;
    }

    private static JToken? SafeToken(object? value)
    {
        if (value is null) return null;
        try { return JToken.FromObject(value); }
        catch (Exception error) { return JObject.FromObject(new { serialization_failed = true, error_type = error.GetType().FullName, error = error.Message }); }
    }

    internal static object WriteArtifact(string outputDir, string relative, byte[] bytes)
    {
        var path = Path.Combine(outputDir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Write(bytes);
        return new { path = relative, size_bytes = bytes.Length, sha256 = Hash(bytes) };
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static void WriteNew(string path, string text)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream);
        writer.Write(text);
    }
}
