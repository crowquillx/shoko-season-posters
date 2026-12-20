// Checks that a plugin built against one Shoko.Abstractions still works with other builds of it. A server whose
// build breaks the plugin still installs it, because every 6.0 build reports the same abstraction version, and then
// fails to load it or misbehaves. In each other build, the plugin must find:
//   - every Shoko.Abstractions type and member it uses;
//   - no new abstract member on a Shoko.Abstractions interface or class it implements, which it cannot implement;
//   - the same value for every constant and enum member, by name, of the Shoko.Abstractions types it uses, since
//     the compiler copied those values into the plugin.
// Usage: AbiCheck <plugin.dll> <the Shoko.Abstractions.dll it was built against> <other Shoko.Abstractions.dll>...
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

if (args.Length < 3)
{
    Console.Error.WriteLine("Usage: AbiCheck <plugin.dll> <the Shoko.Abstractions.dll it was built against> <other Shoko.Abstractions.dll>...");
    return 2;
}

var used = ReadUsed(args[0]);
var builtAgainst = ReadDefined(args[1]);
Console.WriteLine(
    $"{Path.GetFileName(args[0])} uses {used.Types.Count} types and {used.Members.Count} members from Shoko.Abstractions, " +
    $"and implements {used.Implemented.Count} of its types.");

var failed = false;
foreach (var path in args.Skip(2))
{
    var other = ReadDefined(path);
    var problems = used.Types.Where(type => !other.Types.Contains(type)).Select(type => $"type      {type}")
        .Concat(used.Members.Where(member => !other.Members.Contains(member)).Select(member => $"member    {member}"))
        .Concat(
            from implemented in used.Implemented
            where other.Types.Contains(implemented.Key)
            from member in other.AbstractMembersOf(implemented.Key).Except(builtAgainst.AbstractMembersOf(implemented.Key))
            from implementer in implemented.Value
            group implementer by member into byMember
            select $"implement {byMember.Key}, which {string.Join(", ", byMember.Distinct().Order(StringComparer.Ordinal))} does not")
        .Concat(
            from type in used.Types
            from constant in builtAgainst.ConstantsOf(type)
            where other.ConstantsOf(type).TryGetValue(constant.Key, out var value) && value != constant.Value
            select $"constant  {type}::{constant.Key} is {other.ConstantsOf(type)[constant.Key]}, was {constant.Value}")
        .ToList();
    Console.WriteLine($"{path}: {(problems.Count == 0 ? "compatible" : $"{problems.Count} incompatible")}");
    foreach (var line in problems)
        Console.WriteLine($"  {line}");
    failed |= problems.Count > 0;
}

return failed ? 1 : 0;

static Used ReadUsed(string path)
{
    using var stream = File.OpenRead(path);
    using var pe = new PEReader(stream);
    var md = pe.GetMetadataReader();
    var names = new Names(md);

    var abstractions = md.AssemblyReferences
        .Where(handle => md.GetString(md.GetAssemblyReference(handle).Name) == "Shoko.Abstractions")
        .Cast<AssemblyReferenceHandle?>()
        .FirstOrDefault() ?? throw new InvalidOperationException($"{path} does not reference Shoko.Abstractions.");

    bool FromAbstractions(EntityHandle handle)
    {
        while (handle.Kind == HandleKind.TypeReference)
            handle = md.GetTypeReference((TypeReferenceHandle)handle).ResolutionScope;
        return handle.Kind == HandleKind.AssemblyReference && (AssemblyReferenceHandle)handle == abstractions;
    }

    // The Shoko.Abstractions type a type reference or generic instantiation names, if it names one.
    string? AbstractionsType(EntityHandle handle)
    {
        handle = Names.GenericDefinition(md, handle);
        return handle.Kind == HandleKind.TypeReference && FromAbstractions(handle) ? Names.Of(md, (TypeReferenceHandle)handle) : null;
    }

    var types = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var handle in md.TypeReferences)
        if (FromAbstractions(handle))
            types.Add(Names.Of(md, handle));

    var members = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var handle in md.MemberReferences)
    {
        var member = md.GetMemberReference(handle);
        if (AbstractionsType(member.Parent) is { } owner)
            members.Add($"{owner}::{names.Member(md.GetString(member.Name), member.Signature)}");
    }

    // The interfaces and base classes from Shoko.Abstractions that the plugin's own types implement.
    var implemented = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
    foreach (var handle in md.TypeDefinitions)
    {
        var type = md.GetTypeDefinition(handle);
        var bases = type.GetInterfaceImplementations().Select(impl => md.GetInterfaceImplementation(impl).Interface);
        if (!type.BaseType.IsNil)
            bases = bases.Append(type.BaseType);
        foreach (var name in bases.Select(AbstractionsType).OfType<string>())
        {
            if (!implemented.TryGetValue(name, out var implementers))
                implemented[name] = implementers = new SortedSet<string>(StringComparer.Ordinal);
            implementers.Add(Names.Of(md, handle));
        }
    }

    return new Used(types, members, implemented);
}

static Defined ReadDefined(string path)
{
    using var stream = File.OpenRead(path);
    using var pe = new PEReader(stream);
    var md = pe.GetMetadataReader();
    var names = new Names(md);

    var types = new HashSet<string>(StringComparer.Ordinal);
    var members = new HashSet<string>(StringComparer.Ordinal);
    var ownAbstract = new Dictionary<TypeDefinitionHandle, List<string>>();
    var constants = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
    foreach (var handle in md.TypeDefinitions)
    {
        var type = md.GetTypeDefinition(handle);
        var name = Names.Of(md, handle);
        types.Add(name);
        var typeAbstract = ownAbstract[handle] = [];
        foreach (var methodHandle in type.GetMethods())
        {
            var method = md.GetMethodDefinition(methodHandle);
            var member = $"{name}::{names.Member(md.GetString(method.Name), method.Signature)}";
            members.Add(member);
            if ((method.Attributes & MethodAttributes.Abstract) != 0)
                typeAbstract.Add(member);
        }
        foreach (var fieldHandle in type.GetFields())
        {
            var field = md.GetFieldDefinition(fieldHandle);
            members.Add($"{name}::{names.Member(md.GetString(field.Name), field.Signature)}");
            if ((field.Attributes & FieldAttributes.Literal) != 0 && !field.GetDefaultValue().IsNil)
            {
                if (!constants.TryGetValue(name, out var typeConstants))
                    constants[name] = typeConstants = new Dictionary<string, string>(StringComparer.Ordinal);
                typeConstants[md.GetString(field.Name)] = Names.Constant(md, field.GetDefaultValue());
            }
        }
    }
    foreach (var handle in md.ExportedTypes)
        types.Add(Names.Of(md, handle));

    // A type's abstract members include those of the interfaces and base classes it builds on in this assembly.
    var abstractMembers = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
    SortedSet<string> Collect(TypeDefinitionHandle handle)
    {
        var name = Names.Of(md, handle);
        if (abstractMembers.TryGetValue(name, out var found))
            return found;
        var type = md.GetTypeDefinition(handle);
        var all = new SortedSet<string>(ownAbstract[handle], StringComparer.Ordinal);
        var bases = type.GetInterfaceImplementations().Select(impl => md.GetInterfaceImplementation(impl).Interface);
        if (!type.BaseType.IsNil)
            bases = bases.Append(type.BaseType);
        foreach (var baseHandle in bases.Select(baseType => Names.GenericDefinition(md, baseType)))
            if (baseHandle.Kind == HandleKind.TypeDefinition)
                all.UnionWith(Collect((TypeDefinitionHandle)baseHandle));
        return abstractMembers[name] = all;
    }
    foreach (var handle in md.TypeDefinitions)
        Collect(handle);

    return new Defined(types, members, abstractMembers, constants);
}

sealed record Used(SortedSet<string> Types, SortedSet<string> Members, SortedDictionary<string, SortedSet<string>> Implemented);

sealed record Defined(
    HashSet<string> Types,
    HashSet<string> Members,
    Dictionary<string, SortedSet<string>> AbstractMembers,
    Dictionary<string, Dictionary<string, string>> Constants)
{
    public IEnumerable<string> AbstractMembersOf(string type)
        => AbstractMembers.TryGetValue(type, out var members) ? members : [];

    public IReadOnlyDictionary<string, string> ConstantsOf(string type)
        => Constants.TryGetValue(type, out var constants) ? constants : new Dictionary<string, string>();
}

/// <summary>Spells types and member signatures the same way whether they are read from a reference or a definition.</summary>
sealed class Names(MetadataReader md) : ISignatureTypeProvider<string, object?>
{
    public string Member(string name, BlobHandle signature)
    {
        var decoder = new SignatureDecoder<string, object?>(this, md, null);
        var blob = md.GetBlobReader(signature);
        var header = md.GetBlobReader(signature).ReadSignatureHeader();
        if (header.Kind == SignatureKind.Field)
            return $"{name}: {decoder.DecodeFieldSignature(ref blob)}";
        var method = decoder.DecodeMethodSignature(ref blob);
        var arity = method.GenericParameterCount > 0 ? $"``{method.GenericParameterCount}" : "";
        var isStatic = header.IsInstance ? "" : "static ";
        return $"{isStatic}{name}{arity}({string.Join(", ", method.ParameterTypes)}): {method.ReturnType}";
    }

    /// <summary>The generic type a generic instantiation (GENERICINST (CLASS|VALUETYPE) type ...) is made from, or the handle itself.</summary>
    public static EntityHandle GenericDefinition(MetadataReader md, EntityHandle handle)
    {
        if (handle.Kind != HandleKind.TypeSpecification)
            return handle;
        var blob = md.GetBlobReader(md.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
        if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
            return handle;
        blob.ReadByte();
        return blob.ReadTypeHandle();
    }

    /// <summary>Spells a constant's value.</summary>
    public static string Constant(MetadataReader md, ConstantHandle handle)
    {
        var constant = md.GetConstant(handle);
        var blob = md.GetBlobReader(constant.Value);
        return constant.TypeCode switch
        {
            ConstantTypeCode.Boolean => blob.ReadBoolean() ? "true" : "false",
            ConstantTypeCode.Char => $"'{blob.ReadChar()}'",
            ConstantTypeCode.SByte => blob.ReadSByte().ToString(),
            ConstantTypeCode.Byte => blob.ReadByte().ToString(),
            ConstantTypeCode.Int16 => blob.ReadInt16().ToString(),
            ConstantTypeCode.UInt16 => blob.ReadUInt16().ToString(),
            ConstantTypeCode.Int32 => blob.ReadInt32().ToString(),
            ConstantTypeCode.UInt32 => blob.ReadUInt32().ToString(),
            ConstantTypeCode.Int64 => blob.ReadInt64().ToString(),
            ConstantTypeCode.UInt64 => blob.ReadUInt64().ToString(),
            ConstantTypeCode.Single => blob.ReadSingle().ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            ConstantTypeCode.Double => blob.ReadDouble().ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            ConstantTypeCode.String => $"\"{blob.ReadUTF16(blob.Length)}\"",
            _ => "null",
        };
    }

    public static string Of(MetadataReader md, TypeReferenceHandle handle)
    {
        var type = md.GetTypeReference(handle);
        return type.ResolutionScope.Kind == HandleKind.TypeReference
            ? $"{Of(md, (TypeReferenceHandle)type.ResolutionScope)}/{md.GetString(type.Name)}"
            : Qualify(md.GetString(type.Namespace), md.GetString(type.Name));
    }

    public static string Of(MetadataReader md, TypeDefinitionHandle handle)
    {
        var type = md.GetTypeDefinition(handle);
        var declaring = type.GetDeclaringType();
        return declaring.IsNil
            ? Qualify(md.GetString(type.Namespace), md.GetString(type.Name))
            : $"{Of(md, declaring)}/{md.GetString(type.Name)}";
    }

    public static string Of(MetadataReader md, ExportedTypeHandle handle)
    {
        var type = md.GetExportedType(handle);
        return type.Implementation.Kind == HandleKind.ExportedType
            ? $"{Of(md, (ExportedTypeHandle)type.Implementation)}/{md.GetString(type.Name)}"
            : Qualify(md.GetString(type.Namespace), md.GetString(type.Name));
    }

    private static string Qualify(string ns, string name) => ns.Length > 0 ? $"{ns}.{name}" : name;

    public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{new string(',', shape.Rank - 1)}]";
    public string GetByReferenceType(string elementType) => $"{elementType}&";
    public string GetFunctionPointerType(MethodSignature<string> signature) => $"method {signature.ReturnType}({string.Join(", ", signature.ParameterTypes)})";
    public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(", ", typeArguments)}>";
    public string GetGenericMethodParameter(object? genericContext, int index) => $"!!{index}";
    public string GetGenericTypeParameter(object? genericContext, int index) => $"!{index}";
    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => $"{unmodifiedType} {(isRequired ? "modreq" : "modopt")}({modifier})";
    public string GetPinnedType(string elementType) => $"{elementType} pinned";
    public string GetPointerType(string elementType) => $"{elementType}*";
    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
    public string GetSZArrayType(string elementType) => $"{elementType}[]";
    public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => Of(reader, handle);
    public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => Of(reader, handle);
    public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
}
