using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;

sealed class SignatureNames : ISignatureTypeProvider<string, object>
{
    public static readonly SignatureNames Instance = new();

    public string GetArrayType(string elementType, ArrayShape shape) =>
        elementType + "[" + new string(',', shape.Rank - 1) + "]";
    public string GetByReferenceType(string type) => type + "&";
    public string GetFunctionPointerType(MethodSignature<string> signature) => "fn" + Signature(signature);
    public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
        genericType + "<" + string.Join(",", typeArguments) + ">";
    public string GetGenericMethodParameter(object context, int index) => "!!" + index;
    public string GetGenericTypeParameter(object context, int index) => "!" + index;
    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) =>
        unmodifiedType + (isRequired ? " modreq(" : " modopt(") + modifier + ")";
    public string GetPinnedType(string elementType) => elementType + " pinned";
    public string GetPointerType(string elementType) => elementType + "*";
    public string GetPrimitiveType(PrimitiveTypeCode type) => type.ToString();
    public string GetSZArrayType(string elementType) => elementType + "[]";

    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle handle, byte kind)
    {
        var type = r.GetTypeDefinition(handle);
        var enclosing = type.GetDeclaringType();
        return enclosing.IsNil
            ? WithNamespace(r.GetString(type.Namespace), r.GetString(type.Name))
            : GetTypeFromDefinition(r, enclosing, kind) + "+" + r.GetString(type.Name);
    }

    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle handle, byte kind)
    {
        var type = r.GetTypeReference(handle);
        var parent = type.ResolutionScope;
        return parent.Kind == HandleKind.TypeReference
            ? GetTypeFromReference(r, (TypeReferenceHandle)parent, kind) + "+" + r.GetString(type.Name)
            : WithNamespace(r.GetString(type.Namespace), r.GetString(type.Name));
    }

    public string GetTypeFromSpecification(MetadataReader r, object context, TypeSpecificationHandle handle, byte kind) =>
        r.GetTypeSpecification(handle).DecodeSignature(this, context);

    static string WithNamespace(string space, string name) => space.Length == 0 ? name : space + "." + name;

    public static string Signature(MethodSignature<string> signature) =>
        "\x60" + signature.GenericParameterCount + "(" + string.Join(",", signature.ParameterTypes) + ")->" + signature.ReturnType;
}

static class Program
{
    static readonly SignatureNames Types = SignatureNames.Instance;
    static readonly IReadOnlyDictionary<ushort, OpCode> Instructions = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.FieldType == typeof(OpCode))
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(op => unchecked((ushort)op.Value));

    static string Resolve(MetadataReader reader, EntityHandle handle)
    {
        if (handle.IsNil) return "";
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
                return Types.GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0);
            case HandleKind.TypeReference:
                return Types.GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0);
            case HandleKind.TypeSpecification:
                return Types.GetTypeFromSpecification(reader, new object(), (TypeSpecificationHandle)handle, 0);
            case HandleKind.MethodDefinition:
                var method = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                return Resolve(reader, method.GetDeclaringType()) + "::" + reader.GetString(method.Name) +
                       SignatureNames.Signature(method.DecodeSignature(Types, new object()));
            case HandleKind.FieldDefinition:
                var field = reader.GetFieldDefinition((FieldDefinitionHandle)handle);
                return Resolve(reader, field.GetDeclaringType()) + "::" + reader.GetString(field.Name) +
                       ":" + field.DecodeSignature(Types, new object());
            case HandleKind.MemberReference:
                var reference = reader.GetMemberReference((MemberReferenceHandle)handle);
                string signature = reference.GetKind() == MemberReferenceKind.Method
                    ? SignatureNames.Signature(reference.DecodeMethodSignature(Types, new object()))
                    : ":" + reference.DecodeFieldSignature(Types, new object());
                return Resolve(reader, reference.Parent) + "::" + reader.GetString(reference.Name) + signature;
            case HandleKind.MethodSpecification:
                var spec = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                return Resolve(reader, spec.Method) + "<" + string.Join(",", spec.DecodeSignature(Types, new object())) + ">";
            case HandleKind.StandaloneSignature:
                var stand = reader.GetStandaloneSignature((StandaloneSignatureHandle)handle);
                return stand.GetKind() == StandaloneSignatureKind.Method
                    ? SignatureNames.Signature(stand.DecodeMethodSignature(Types, new object()))
                    : string.Join(",", stand.DecodeLocalSignature(Types, new object()));
            case HandleKind.ModuleReference:
                return reader.GetString(reader.GetModuleReference((ModuleReferenceHandle)handle).Name);
            default:
                return handle.Kind + ":" + MetadataTokens.GetToken(handle);
        }
    }

    static IEnumerable<string> NormalizeIl(MetadataReader reader, byte[] bytes)
    {
        int at = 0;
        while (at < bytes.Length)
        {
            ushort value = bytes[at++];
            if (value == 0xfe) value = (ushort)(0xfe00 | bytes[at++]);
            var op = Instructions[value];
            int operandLength = op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 * (1 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at, 4))),
                _ => 4
            };
            string operand = op.OperandType switch
            {
                OperandType.InlineString =>
                    reader.GetUserString(MetadataTokens.UserStringHandle(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at, 4)) & 0xffffff)),
                OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineSig or OperandType.InlineTok or OperandType.InlineType =>
                    Resolve(reader, MetadataTokens.EntityHandle(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at, 4)))),
                _ => Convert.ToHexString(bytes.AsSpan(at, operandLength))
            };
            yield return op.Name + " " + operand;
            at += operandLength;
        }
    }

    public static void Main(string[] args)
    {
        using var file = File.OpenRead(args[0]);
        using var image = new PEReader(file);
        var reader = image.GetMetadataReader();
        var methodMap = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var handle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(handle);
            var key = Resolve(reader, handle);
            if (method.RelativeVirtualAddress == 0)
            {
                var import = method.GetImport();
                methodMap.Add(key, new {
                    Attributes = method.Attributes.ToString(),
                    Module = import.Module.IsNil ? "" : Resolve(reader, import.Module),
                    ImportedName = import.Name.IsNil ? "" : reader.GetString(import.Name),
                    ImportAttributes = import.Attributes.ToString()
                });
                continue;
            }

            var body = image.GetMethodBody(method.RelativeVirtualAddress);
            methodMap.Add(key, new {
                Attributes = method.Attributes.ToString(),
                body.MaxStack,
                body.LocalVariablesInitialized,
                Locals = Resolve(reader, body.LocalSignature),
                Traps = body.ExceptionRegions.Select(region => new {
                    Kind = region.Kind.ToString(), region.TryOffset, region.TryLength, region.HandlerOffset, region.HandlerLength,
                    region.FilterOffset, CatchType = Resolve(reader, region.CatchType)
                }).ToArray(),
                Il = NormalizeIl(reader, body.GetILBytes()!).ToArray()
            });
        }
        var result = new
        {
            AssemblyReferences = reader.AssemblyReferences.Select(handle =>
            {
                var reference = reader.GetAssemblyReference(handle);
                return reader.GetString(reference.Name) + "/" + reference.Version;
            }).Order().ToArray(),
            Resources = reader.ManifestResources.Select(h => reader.GetString(reader.GetManifestResource(h).Name)).Order().ToArray(),
            Methods = methodMap
        };
        File.WriteAllText(args[1], JsonSerializer.Serialize(result));
    }
}
