using System.Buffers.Binary;
using CUE4Parse.MappingsProvider;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Assets.Objects.Properties;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.IO.Objects;
using Newtonsoft.Json.Linq;
using UnrealAssetScout.Export.Processors;

namespace UnrealAssetScout.Tests;

public sealed class MaterialPropertyCaptureTests
{
    private static JObject Selection() => JObject.FromObject(new {
        schema="uas.material_shader_diagnostic.selection.v1",report_name="material_property_capture.json",
        source_objects=new[]{"/Game/M_Test"},capture_material_properties=true,
        source_report=new {path="source_report.json",sha256=new string('a',64)}
    });

    [Fact]
    public void CaptureDefaultsOffAndRejectsMixedOrAmbiguousConfiguration()
    {
        Assert.False(MaterialShaderDiagnostic.ReadPropertyCapture(new JObject()));
        Assert.True(MaterialShaderDiagnostic.ReadPropertyCapture(Selection()));
        var bad=Selection();bad["capture_material_properties"]="true";
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.ReadPropertyCapture(bad));
        bad=Selection();bad["shader_library_request"]=new JObject();
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.ReadPropertyCapture(bad));
        bad=Selection();bad["write_material"]=true;
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.ReadPropertyCapture(bad));
        bad=Selection();bad.Remove("source_report");
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.ReadPropertyCapture(bad));
        bad=Selection();bad["source_report"]!["sha256"]=new string('x',64);
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.ReadPropertyCapture(bad));
    }

    [Fact]
    public void ExactOriginalReportHashAndSelectionAreRequiredWithoutFixedCount()
    {
        using var dir=new TempDir();var path=dir.File("original.json");
        File.WriteAllText(path,new JObject {
            ["schema"]="uas.original_material_shader_diagnostic.v1",["errors"]=0,
            ["rows"]=new JArray(new JObject { ["source_object"]="/Game/M_Test",
                ["source_package_sha256"]=new string('b',64),["status"]="complete_n"})
        }.ToString());
        var selection=Selection();selection["source_report"]!["path"]=path;
        selection["source_report"]!["sha256"]=MaterialShaderDiagnostic.Hash(File.ReadAllBytes(path));
        var result=MaterialShaderDiagnostic.ReadCaptureSourceReport(selection,["/Game/M_Test"]);
        Assert.Equal(new string('b',64),result["/Game/M_Test"]);
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.ReadCaptureSourceReport(selection,["/Game/Other"]));
        File.AppendAllText(path," ");
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.ReadCaptureSourceReport(selection,["/Game/M_Test"]));
    }

    [Fact]
    public void PrefixUsesZenExportOffsetAndExactShaderTailWitness()
    {
        var bytes=Enumerable.Range(0,64).Select(x=>(byte)x).ToArray();
        var shader=new FMaterialShaderReadDiagnostic();shader.Begin(18,24,32);
        shader.SerializedShaderRange=bytes[18..24];
        var result=MaterialShaderDiagnostic.PropertyPrefix(bytes,8,40,4,12,shader);
        Assert.Equal(12,result.Start);Assert.Equal(24,result.End);Assert.Equal(18,result.ShaderStart);
        Assert.Equal(bytes[12..18],result.Prefix);
        shader.SerializedShaderRange[0]^=1;
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.PropertyPrefix(bytes,8,40,4,12,shader));
        shader.SerializedShaderRange=bytes[18..24];
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.PropertyPrefix(bytes,8,41,4,12,shader));
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.PropertyPrefix(bytes,8,40,5,12,shader));
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.PropertyPrefix(bytes,8,40,4,100,shader));
    }

    private static (byte[] Prefix,FPropertyTag[] Tags,Struct Mapping) Properties()
    {
        // Skip schema 0; schema 1 has one byte; schema 2 is zero-masked.
        var prefix=new byte[8];BinaryPrimitives.WriteUInt16LittleEndian(prefix,0x0581);
        prefix[2]=2;prefix[3]=7;
        var mapping=new Struct(null,"Material",null,new Dictionary<int,PropertyInfo> {
            [0]=new(0,"Absent",new PropertyType("BoolProperty")),
            [1]=new(0,"Byte",new PropertyType("ByteProperty")),
            [2]=new(0,"Zero",new PropertyType("BoolProperty")),
            [3]=new(0,"AlsoAbsent",new PropertyType("BoolProperty"))
        },4);
        FPropertyTag[] tags=[new() {Name=new FName("Byte"),PropertyType=new FName("ByteProperty"),Size=1,Tag=new ByteProperty(7)},
            new() {Name=new FName("Zero"),PropertyType=new FName("BoolProperty"),Size=0,Tag=new BoolProperty(false)}];
        return(prefix,tags,mapping);
    }

    [Fact]
    public void HeaderMaskSchemaAndActualTagsDistinguishZeroValueAndAbsent()
    {
        var (prefix,tags,mapping)=Properties();
        var value=MaterialShaderDiagnostic.CaptureUnversionedProperties(prefix,tags,mapping,1000);
        Assert.Equal(3,value.Value<int>("header_size_bytes"));
        Assert.Equal(new[]{false,true},value["zero_mask"]!.Values<bool>().ToArray());
        var rows=(JArray)value["properties"]!;
        Assert.Equal("serialized_value",rows[0]!.Value<string>("serialized_state"));
        Assert.Equal(1003,rows[0]!.Value<long>("package_offset"));
        Assert.Equal(7,rows[0]!.Value<int>("value"));
        Assert.Equal("zero_mask",rows[1]!.Value<string>("serialized_state"));
        Assert.Equal(1,rows[1]!.Value<int>("zero_mask_index"));
        Assert.Equal(1004,rows[1]!.Value<long>("package_offset"));
        Assert.Equal(4,value.Value<int>("remaining_prefix_bytes"));
        Assert.Equal("absent",value["schema_fields"]![0]!.Value<string>("serialized_state"));
        Assert.Null(value["schema_fields"]![0]!["value"]);
        Assert.False(value.Value<bool>("defaults_inferred"));
    }

    [Fact]
    public void HeaderTagMismatchUnknownMappingAndNonzeroSizeForZeroAreRejected()
    {
        var (prefix,tags,mapping)=Properties();
        tags[1].Size=1;
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.CaptureUnversionedProperties(prefix,tags,mapping,0));
        tags[1].Size=0;tags[0].Name=new FName("Wrong");
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.CaptureUnversionedProperties(prefix,tags,mapping,0));
        tags[0].Name=new FName("Byte");mapping.Properties.Remove(1);
        Assert.Throws<InvalidDataException>(()=>MaterialShaderDiagnostic.CaptureUnversionedProperties(prefix,tags,mapping,0));
    }

    [Fact]
    public void RawArtifactsPreserveExactBytesAndNeverOverwrite()
    {
        using var dir=new TempDir();byte[] bytes=[3,1,4,1,5];
        MaterialShaderDiagnostic.WriteArtifact(dir.Path,"materials/M_Test/source.uasset",bytes);
        Assert.Equal(bytes,File.ReadAllBytes(Path.Combine(dir.Path,"materials/M_Test/source.uasset")));
        Assert.Throws<IOException>(()=>MaterialShaderDiagnostic.WriteArtifact(dir.Path,"materials/M_Test/source.uasset",bytes));
    }

    private sealed class ExistingNameOnly : ResolvedObject
    {
        public ExistingNameOnly():base(null!) { }
        public override FName Name=>new("Default__Material");
        public override ResolvedObject? Outer=>throw new InvalidOperationException("Outer must not be followed");
        public override Lazy<UObject>? Object=>throw new InvalidOperationException("Object must not be loaded");
    }

    [Fact]
    public void ExistingScriptTemplateNameNeedsNoObjectOrOuterLoadAndUnknownImportStaysUnknown()
    {
        var existing=new ExistingNameOnly();
        var script=new FPackageObjectIndex(((ulong)EType.ScriptImport<<FPackageObjectIndex.TypeShift)|42);
        var value=MaterialShaderDiagnostic.CaptureObjectReference(script,existing,null);
        Assert.Equal("Default__Material",value.Value<string>("resolved_name"));
        Assert.False(value.Value<bool>("object_loaded_for_capture"));
        var external=new FPackageObjectIndex(((ulong)EType.PackageImport<<FPackageObjectIndex.TypeShift)|42);
        value=MaterialShaderDiagnostic.CaptureObjectReference(external,existing,null);
        Assert.Null(value.Value<string>("resolved_name"));
        Assert.Equal("unresolved_not_followed",value.Value<string>("resolution_status"));
        Assert.False(value.Value<bool>("default_value_proven"));
    }
}
