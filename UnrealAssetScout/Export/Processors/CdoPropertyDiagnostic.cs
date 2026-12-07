using System;
using System.IO;
using System.Linq;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.MappingsProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnrealAssetScout.Package;

namespace UnrealAssetScout.Export.Processors;

// Exact, offline CDO header provenance. Reuses the existing header capture;
// it neither changes deserialization nor constructs effective/default values.
internal static class CdoPropertyDiagnostic
{
    internal sealed record Selection(string Package, string CdoName, string[] Fields, string ReportName,
        bool ExactPlainObject = false, int? ExportIndex = null, string? ClassName = null);

    internal static Selection ReadSelection(string path)
    {
        var input = JObject.Parse(File.ReadAllText(path));
        if (input.Value<string>("schema") == "uas.plain_object_property_diagnostic.selection.v1")
            return ReadPlainObjectSelection(input);
        if (input.Value<string>("schema") != "uas.cdo_property_diagnostic.selection.v1" ||
            !input.Properties().Select(p => p.Name).Order().SequenceEqual(
                new[] { "cdo_name", "fields", "package", "report_name", "schema" }))
            throw new InvalidDataException("CDO diagnostic requires only its exact package, cdo_name, fields and report_name.");
        var package = input.Value<string>("package") ?? "";
        var cdo = input.Value<string>("cdo_name") ?? "";
        var fields = (input["fields"] as JArray)?.Select(v => v.Type == JTokenType.String ? v.Value<string>()! : "").ToArray() ?? [];
        var report = input.Value<string>("report_name") ?? "";
        if (!package.StartsWith("/Game/", StringComparison.Ordinal) ||
            package[6..].Split('/').Any(p => p.Length == 0 || p.IndexOfAny(['.', '\\', ':', '*', '?', '\0']) >= 0) ||
            !cdo.StartsWith("Default__", StringComparison.Ordinal) || cdo.Length == 9 ||
            cdo.IndexOfAny(['/', '\\', ':', '.', '*', '?', '\0']) >= 0 || fields.Length == 0 ||
            fields.Any(p => string.IsNullOrWhiteSpace(p) || p.IndexOfAny(['/', '\\', '*', '?', '\0']) >= 0) ||
            fields.Distinct(StringComparer.Ordinal).Count() != fields.Length ||
            Path.GetFileName(report) != report || !report.EndsWith(".json", StringComparison.Ordinal))
            throw new InvalidDataException("CDO diagnostic requires one exact package/CDO, unique field names and a plain JSON report filename.");
        return new Selection(package, cdo, fields, report);
    }

    private static Selection ReadPlainObjectSelection(JObject input)
    {
        if (!input.Properties().Select(p => p.Name).Order().SequenceEqual(new[] {
                "class_name", "export_index", "fields", "mode", "object_name", "package", "report_name", "schema" }) ||
            input.Value<string>("mode") != "exact_plain_object")
            throw new InvalidDataException("Plain-object diagnostic requires its explicit mode, package, export_index, object_name, class_name, fields and report_name.");
        var package = input.Value<string>("package") ?? "";
        var name = input.Value<string>("object_name") ?? "";
        var className = input.Value<string>("class_name") ?? "";
        var report = input.Value<string>("report_name") ?? "";
        var fields = (input["fields"] as JArray)?.Select(v => v.Type == JTokenType.String ? v.Value<string>()! : "").ToArray() ?? [];
        if (input["export_index"]?.Type != JTokenType.Integer ||
            !int.TryParse(input["export_index"]!.ToString(), out var exportIndex) || exportIndex < 0 ||
            !package.StartsWith("/Game/", StringComparison.Ordinal) ||
            package[6..].Split('/').Any(p => p.Length == 0 || p.IndexOfAny(['.', '\\', ':', '*', '?', '\0']) >= 0) ||
            string.IsNullOrWhiteSpace(name) || name.StartsWith("Default__", StringComparison.Ordinal) ||
            name.IndexOfAny(['/', '\\', ':', '.', '*', '?', '\0']) >= 0 ||
            string.IsNullOrWhiteSpace(className) || className.IndexOfAny(['/', '\\', ':', '.', '*', '?', '\0']) >= 0 ||
            fields.Length == 0 || fields.Any(f => string.IsNullOrWhiteSpace(f) || f.IndexOfAny(['/', '\\', '*', '?', '\0']) >= 0) ||
            fields.Distinct(StringComparer.Ordinal).Count() != fields.Length ||
            Path.GetFileName(report) != report || !report.EndsWith(".json", StringComparison.Ordinal))
            throw new InvalidDataException("Plain-object diagnostic requires one exact non-CDO object/index/class, exact package, unique fields and plain JSON report name.");
        return new Selection(package, name, fields, report, true, exportIndex, className);
    }

    internal static void RequirePlainObjectIdentity(Selection selected, UObject value, int actualExportIndex)
    {
        if (!selected.ExactPlainObject || selected.ExportIndex != actualExportIndex ||
            value.Name != selected.CdoName || value.GetType() != typeof(UObject) ||
            value.Flags.HasFlag(EObjectFlags.RF_ClassDefaultObject))
            throw new InvalidDataException("Plain-object diagnostic requires the exact indexed plain UObject instance; CDOs and specialized native prefixes are refused.");
    }

    internal static Struct RequireMappings(Selection selected, UObject value, UStruct? sourceClass,
        TypeMappings? mappings, bool classOwnedByPackage)
    {
        if (selected.ExactPlainObject)
        {
            // Match UObject.DeserializePropertiesUnversioned for a script-class
            // instance: use its actual class-named existing usmap, never a fake
            // same-package generated schema or a CDO/template default expansion.
            if (value.GetType() != typeof(UObject) || value.Flags.HasFlag(EObjectFlags.RF_ClassDefaultObject) ||
                sourceClass is not UScriptClass || sourceClass.Name != selected.ClassName ||
                mappings is null || !mappings.Types.TryGetValue(sourceClass.Name, out var actual) ||
                actual.Name != sourceClass.Name)
                throw new InvalidDataException("Selected plain object must bind to its exact actual script class and existing usmap schema.");
            return actual;
        }
        // Preserve the original CDO domain, including its UScriptClass refusal.
        if (value.GetType() != typeof(UObject) || !value.Flags.HasFlag(EObjectFlags.RF_ClassDefaultObject))
            throw new InvalidDataException("Selected export must be one plain UObject CDO; specialized native prefixes are not guessed.");
        if (sourceClass is null || sourceClass is UScriptClass ||
            sourceClass.Name != selected.CdoName[9..] || !classOwnedByPackage)
            throw new InvalidDataException("Selected CDO must bind to its actual same-package generated class schema.");
        return new SerializedStruct(mappings, sourceClass);
    }

    internal static int Write(AbstractVfsFileProvider provider, string selectionPath, string outputDir)
    {
        var selected = ReadSelection(selectionPath);
        var reportPath = Path.Combine(outputDir, selected.ReportName);
        if (File.Exists(reportPath))
            throw new IOException("Existing CDO diagnostic sidecar is not overwritten; use a fresh output/report.");
        if (!provider.TryGetGameFile(selected.Package + ".uasset", out var file))
            throw new FileNotFoundException("Selected original CDO package is not mounted", selected.Package);
        var context = PackageLoadSupport.PreparePackageForExport(provider, file, false);
        if (context.Package is not IoPackage package ||
            !package.HasFlags(EPackageFlags.PKG_UnversionedProperties))
            throw new InvalidDataException("This exact CDO diagnostic requires an unversioned IoStore package.");
        UObject cdo;
        int exportIndex;
        if (selected.ExactPlainObject)
        {
            // This new explicit mode loads only its one selected package export.
            exportIndex = selected.ExportIndex!.Value;
            if (exportIndex >= package.ExportMapLength)
                throw new InvalidDataException("Plain-object export_index is outside the selected package.");
            cdo = package.ExportsLazy[exportIndex].Value;
            RequirePlainObjectIdentity(selected, cdo, exportIndex);
            var classIndex = package.ExportMap[exportIndex].ClassIndex;
            if (!classIndex.IsScriptImport &&
                !(classIndex.IsExport && ReferenceEquals(cdo.Class?.Package, package)))
                throw new InvalidDataException("Plain-object class must be existing script metadata or the same package; external packages are not followed.");
        }
        else
        {
            var exports = ((IPackage)package).GetExports().ToArray();
            var candidates = exports.Where(x => x.Name == selected.CdoName).ToArray();
            if (candidates.Length != 1 || candidates[0].GetType() != typeof(UObject) ||
                !candidates[0].Flags.HasFlag(EObjectFlags.RF_ClassDefaultObject))
                throw new InvalidDataException("Selected export must be one plain UObject CDO; specialized native prefixes are not guessed.");
            cdo = candidates[0];
            exportIndex = Array.FindIndex(package.ExportsLazy, x => ReferenceEquals(x.Value, cdo));
        }
        var sourceClass = cdo.Class?.Object?.Value as UStruct;
        var mappings = RequireMappings(selected, cdo, sourceClass, package.Mappings,
            sourceClass is not null && ReferenceEquals(sourceClass.Owner, package));
        using var raw = file.CreateReader();
        if (raw.Versions.Game < EGame.GAME_UE5_3 || raw.Length > int.MaxValue)
            throw new InvalidDataException("CDO prefix capture is bounded to UE5.3+ Zen layout and an int-sized source archive.");
        var bytes = raw.ReadBytes((int)raw.Length);
        using var archive = new FByteArchive("CdoPropertyCapture", bytes, raw.Versions);
        var zen = new FZenPackageSummary(archive);
        if (exportIndex < 0 || !ReferenceEquals(package.ExportsLazy[exportIndex].Value, cdo) ||
            package.Summary.ExportOffset != zen.ExportMapOffset)
            throw new InvalidDataException("Source CDO export-map identity does not match the mounted package.");
        var export = package.ExportMap[exportIndex];
        var start = checked((long)zen.HeaderSize + (long)export.CookedSerialOffset);
        var end = checked(start + (long)export.CookedSerialSize);
        if (start < zen.HeaderSize || end < start || end > bytes.Length)
            throw new InvalidDataException("Source CDO export range is outside the exact original package.");
        // Plain UObject starts with its property stream. Do not parse a Rig's
        // compiled VM as a property header and do not invoke any native body.
        var prefix = bytes.AsSpan(checked((int)start), checked((int)(end - start))).ToArray();
        var capture = MaterialShaderDiagnostic.CaptureUnversionedProperties(prefix, cdo.Properties, mappings, start);
        capture["schema"] = selected.ExactPlainObject ? "uas.plain_object_property_capture.v1" : "uas.cdo_property_capture.v1";
        capture.Remove("material_class");
        capture["class_name"] = sourceClass!.Name;
        capture["package"] = selected.Package;
        if (selected.ExactPlainObject)
        {
            capture["selection_mode"] = "exact_plain_object";
            capture["object_name"] = cdo.Name;
            capture["object_flags"] = cdo.Flags.ToString();
            capture["schema_source"] = "actual_script_class_existing_usmap";
        }
        else capture["cdo_name"] = cdo.Name;
        capture["export_index"] = exportIndex;
        capture["export_start_package_offset"] = start;
        capture["export_end_package_offset"] = end;
        capture["offset_basis"] = "decompressed selected uasset bytes: Zen HeaderSize + ExportMap.CookedSerialOffset";
        capture["header_bytes_hex"] = Convert.ToHexString(prefix.AsSpan(0, capture.Value<int>("header_size_bytes"))).ToLowerInvariant();
        capture["class_reference"] = MaterialShaderDiagnostic.CaptureObjectReference(export.ClassIndex, cdo.Class, package);
        // IoPackage stores UObject.Template only for ResolvedExportObject, so
        // an actual ScriptImport template loses its metadata wrapper there.
        // Recover only that dictionary-backed name, never Template.Object or
        // a PackageImport (which could load a second package).
        var templateMetadata = cdo.Template;
        if (selected.ExactPlainObject && templateMetadata is null && export.TemplateIndex.IsScriptImport)
            templateMetadata = package.ResolveObjectIndex(export.TemplateIndex);
        capture["template_reference"] = MaterialShaderDiagnostic.CaptureObjectReference(export.TemplateIndex, templateMetadata, package);
        var selectedRows = new JArray();
        var schema = (JArray)capture["schema_fields"]!;
        var values = (JArray)capture["properties"]!;
        foreach (var name in selected.Fields)
        {
            var fields = schema.OfType<JObject>().Where(p => p.Value<string>("name") == name && p.Value<int>("array_index") == 0).ToArray();
            if (fields.Length != 1)
                throw new InvalidDataException("Selected CDO field must resolve to one real schema entry: " + name);
            var field = fields[0];
            var index = field.Value<int>("schema_index");
            var actual = values.OfType<JObject>().SingleOrDefault(p => p.Value<int>("schema_index") == index);
            var row = (JObject)field.DeepClone();
            row["present"] = actual is not null;
            row["serialized_value_proven"] = actual is not null;
            row["value_origin"] = actual is null ? "unrecorded" : actual.Value<string>("serialized_state") == "zero_mask" ? "zero_header" : "serialized_payload";
            row["state"] = actual is null ? "absent" : actual.Value<string>("serialized_state") == "zero_mask" ? "zero" : "present";
            row["zero_mask_index"] = actual?["zero_mask_index"]?.DeepClone();
            row["effective_default_proven"] = false;
            if (actual is not null && actual["zero_mask_index"]?.Type == JTokenType.Integer)
                row["zero_mask_bit"] = capture["zero_mask"]![actual.Value<int>("zero_mask_index")]!.DeepClone();
            else row["zero_mask_bit"] = null;
            var cursor = 0;
            row["header_region"] = "not_covered_by_header";
            for (var fi = 0; fi < ((JArray)capture["fragments"]!).Count; fi++)
            {
                var fragment = (JObject)capture["fragments"]![fi]!;
                var first = cursor + fragment.Value<int>("SkipNum");
                var last = first + fragment.Value<int>("ValueNum");
                if (index >= cursor && index < last)
                {
                    row["header_fragment_index"] = fi;
                    row["header_fragment"] = fragment.DeepClone();
                    row["header_fragment_bytes_hex"] = Convert.ToHexString(prefix.AsSpan(fi * 2, 2)).ToLowerInvariant();
                    row["header_region"] = index < first ? "skipped" : "value_range";
                    break;
                }
                cursor = last;
            }
            if (actual is not null)
            {
                row["actual_tag"] = actual.DeepClone();
                row["value"] = actual["value"]?.DeepClone();
            }
            // An absent row has no synthetic value, zero, false, or empty array.
            selectedRows.Add(row);
        }
        capture["selected_fields"] = selectedRows;
        capture["defaults_inferred"] = false;
        capture["object_values_modified"] = false;
        capture["effective_cdo_defaults_expanded"] = false;
        if (selected.ExactPlainObject) capture["template_defaults_followed"] = false;
        Directory.CreateDirectory(outputDir);
        MaterialShaderDiagnostic.WriteNew(reportPath, capture.ToString(Formatting.Indented));
        return 0;
    }
}
