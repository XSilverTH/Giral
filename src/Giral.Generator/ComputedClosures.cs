using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Giral.Generator;

internal static class ComputedClosures
{
    private const string AttributeName = "Giral.ComponentPropertyAttribute";
    private const string RuleId = "GIRAL026";
    private static readonly DiagnosticDescriptor InvalidClosure = new(
        RuleId, "Invalid computed closure", "{0}", "Giral", DiagnosticSeverity.Error, true);

    internal sealed class Callback
    {
        internal Callback(string handler, string generatedName, IMethodSymbol method,
            IReadOnlyList<Argument> arguments, Scalar result)
        {
            Handler = handler;
            GeneratedName = generatedName;
            Method = method;
            Arguments = arguments;
            Result = result;
        }

        public string Handler { get; }
        internal string GeneratedName { get; }
        internal IMethodSymbol Method { get; }
        internal IReadOnlyList<Argument> Arguments { get; }
        internal Scalar Result { get; }
    }

    internal sealed class Argument
    {
        internal Argument(Scalar scalar, string? lookupId, string? propertyName, string? constant)
        { Scalar = scalar; LookupId = lookupId; PropertyName = propertyName; Constant = constant; }
        internal Scalar Scalar { get; }
        internal string? LookupId { get; }
        internal string? PropertyName { get; }
        internal string? Constant { get; }
    }

    internal sealed class Scalar
    {
        internal Scalar(string nativeType, string clrType, string abiType, bool isString, bool nullable)
        { NativeType = nativeType; ClrType = clrType; AbiType = abiType; IsString = isString; Nullable = nullable; }
        internal string NativeType { get; }
        internal string ClrType { get; }
        internal string AbiType { get; }
        internal bool IsString { get; }
        internal bool Nullable { get; }
    }

    internal static bool TryCreate(SourceProductionContext context, INamedTypeSymbol owner, XElement root,
        Func<XElement, (ITypeSymbol? Type, NativeTypeEntry? NativeEntry)> resolveType, out List<Callback> callbacks)
    {
        callbacks = new List<Callback>();
        var success = true;
        var seen = new Dictionary<string, Callback>(StringComparer.Ordinal);
        foreach (var closure in root.DescendantsAndSelf().Where(element => element.Name.LocalName == "closure"))
        {
            var handler = (string?)closure.Attribute("function");
            if (string.IsNullOrWhiteSpace(handler))
            {
                Report(context, owner, "A closure is missing its function name.");
                success = false;
                continue;
            }

            if (!TryNativeScalar((string?)closure.Attribute("type"), out var result))
            {
                Report(context, owner, "Computed closure '" + handler + "' has unsupported or missing native return type '" + ((string?)closure.Attribute("type") ?? "(missing)") + "'.");
                success = false;
                continue;
            }

            var args = new List<Argument>();
            var valid = true;
            foreach (var item in closure.Elements())
            {
                if (item.Name.LocalName == "lookup")
                {
                    var propertyName = (string?)item.Attribute("name");
                    var id = item.Value?.Trim() ?? "";
                    if (item.HasElements || string.IsNullOrWhiteSpace(propertyName))
                    {
                        Report(context, owner, $"Computed closure '{handler}' requires a direct scalar property lookup.");
                        valid = false;
                        continue;
                    }
                    var objectElement = id.Length == 0
                        ? root.DescendantsAndSelf().FirstOrDefault(element => element.Name.LocalName == "template")
                        : root.DescendantsAndSelf().FirstOrDefault(element =>
                            (element.Name.LocalName == "object" && string.Equals((string?)element.Attribute("id"), id, StringComparison.Ordinal) ||
                             element.Name.LocalName == "template" && string.Equals((string?)element.Attribute("class"), id, StringComparison.Ordinal)));
                    var resolvedTarget = objectElement == null ? (Type: (ITypeSymbol?)null, NativeEntry: (NativeTypeEntry?)null) : resolveType(objectElement);
                    var sourceType = resolvedTarget.Type;
                    var nativeEntry = resolvedTarget.NativeEntry;
                    if (objectElement == null || (sourceType == null && nativeEntry == null))
                    {
                        Report(context, owner, "Computed closure '" + handler + "' lookup '" + id + "' refers to an unknown object or native type.");
                        valid = false;
                        continue;
                    }
                    var declaredClass = (string?)item.Attribute("type");
                    var objectClass = (string?)objectElement.Attribute("class");
                    if (declaredClass != null && objectClass != null &&
                        !string.Equals(declaredClass, objectClass, StringComparison.Ordinal) &&
                        !string.Equals(declaredClass, (string?)objectElement.Attribute("parent"), StringComparison.Ordinal))
                    {
                        Report(context, owner, "Computed closure '" + handler + "' lookup '" + id + "' declares type '" + declaredClass + "' but the object is '" + objectClass + "'.");
                        valid = false;
                        continue;
                    }
                    if (!TryResolveLookup(sourceType, nativeEntry, propertyName!, out var memberType) ||
                        !TryInferScalar(memberType!, out var checkedScalar))
                    {
                        Report(context, owner, "Computed closure '" + handler + "' lookup '" + id + "." + propertyName + "' has no unique public supported scalar getter or matching component property.");
                        valid = false;
                        continue;
                    }
                    args.Add(new Argument(checkedScalar, id, propertyName, null));
                }
                else if (item.Name.LocalName == "constant")
                {
                    var nativeType = (string?)item.Attribute("type");
                    if (!TryNativeScalar(nativeType, out var scalar) || item.Value == null)
                    {
                        Report(context, owner, "Computed closure '" + handler + "' contains a constant with unsupported or missing native type/value.");
                        valid = false;
                        continue;
                    }
                    if (!IsValidConstant(item.Value, scalar))
                    {
                        Report(context, owner, "Computed closure '" + handler + "' contains invalid '" + nativeType + "' constant '" + item.Value + "'.");
                        valid = false;
                        continue;
                    }
                    args.Add(new Argument(scalar, null, null, item.Value));
                }
                else if (item.Name.LocalName == "closure")
                {
                    Report(context, owner, "Nested closure '" + ((string?)item.Attribute("function") ?? "(missing function)") + "' requires an explicit scalar result type and cannot be used as a scalar callback argument.");
                    valid = false;
                }
                else
                {
                    Report(context, owner, "Computed closure '" + handler + "' contains unsupported argument element '" + item.Name.LocalName + "'.");
                    valid = false;
                }
            }
            if (!valid)
            {
                success = false;
                continue;
            }

            var candidates = owner.GetMembers(handler!).OfType<IMethodSymbol>().Where(method =>
                method.IsStatic && method.MethodKind == MethodKind.Ordinary && !method.IsGenericMethod &&
                !method.ReturnsByRef && !method.ReturnsByRefReadonly &&
                method.Parameters.Length == args.Count &&
                method.Parameters.All(parameter => parameter.RefKind == RefKind.None && !parameter.IsParams && !parameter.IsOptional) &&
                args.Select((argument, index) => IsSameSupportedType(method.Parameters[index].Type, argument.Scalar)).All(match => match) &&
                IsSameSupportedType(method.ReturnType, result)).ToArray();
            if (candidates.Length != 1)
            {
                Report(context, owner, "Computed closure '" + handler + "' must identify exactly one public or non-public static method with the exact supported scalar signature; found " + candidates.Length.ToString(CultureInfo.InvariantCulture) + ".");
                success = false;
                continue;
            }

            var method = candidates[0];
            if (seen.TryGetValue(handler!, out var previous))
            {
                if (!SymbolEqualityComparer.Default.Equals(previous.Method, method))
                {
                    Report(context, owner, $"Computed closure '{handler}' is reused with incompatible scalar signatures.");
                    success = false;
                }
                continue;
            }
            var generatedName = "_giral_computed_" + callbacks.Count.ToString(CultureInfo.InvariantCulture);
            var callback = new Callback(handler!, generatedName, method, args, result);
            seen.Add(handler!, callback);
            callbacks.Add(callback);
        }
        return success;
    }

    internal static void AppendRegistrations(StringBuilder builder, List<Callback> callbacks, string scope, string indent)
    {
        foreach (var callback in callbacks)
        {
            builder.Append(indent).Append("global::Giral.ComponentTemplate.AddCallback(").Append(scope).Append(", ")
                .Append(SymbolDisplay.FormatLiteral(callback.Handler, true)).Append(", (nint)(delegate* unmanaged[Cdecl]<")
                .Append(AbiParameters(callback)).Append(", ").Append(callback.Result.AbiType)
                .Append(">)&").Append(callback.GeneratedName).AppendLine(");");
        }
    }

    internal static void AppendTrampolines(StringBuilder builder, List<Callback> callbacks)
    {
        foreach (var callback in callbacks)
        {
            builder.AppendLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]")
                .Append("private static ").Append(callback.Result.AbiType).Append(' ').Append(callback.GeneratedName)
                .Append('(').Append(AbiParameters(callback, true)).AppendLine(")")
                .AppendLine("{")
                .AppendLine("    try")
                .AppendLine("    {");
            var arguments = new List<string>(callback.Arguments.Count);
            for (var i = 0; i < callback.Arguments.Count; i++)
                arguments.Add(RenderArgument(callback.Arguments[i].Scalar, i, callback.Method.Parameters[i].NullableAnnotation));
            var call = callback.Method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "." + Escape(callback.Method.Name) + "(" + string.Join(", ", arguments) + ")";
            if (callback.Result.IsString)
                builder.Append("        return global::Giral.ComponentTemplate.DuplicateUtf8(").Append(call).AppendLine(");");
            else if (callback.Result.ClrType == "bool")
                builder.Append("        return ").Append(call).AppendLine(" ? 1 : 0;");
            else
                builder.Append("        return ").Append(call).AppendLine(";");
            builder.AppendLine("    }")
                .AppendLine("    catch (global::System.Exception exception)")
                .AppendLine("    {")
                .Append("        global::Giral.ComponentTemplate.Report(exception, \"ComputedExpression\", ")
                .Append(SymbolDisplay.FormatLiteral(callback.Method.Name, true)).AppendLine(");")
                .Append("        return ").Append(DefaultAbi(callback.Result)).AppendLine(";")
                .AppendLine("    }")
                .AppendLine("}");
        }
    }

    private static string AbiParameters(Callback callback, bool names = false)
    {
        var parameters = new List<string>(callback.Arguments.Count + 2) { names ? "nint evaluationObject" : "nint" };
        for (var i = 0; i < callback.Arguments.Count; i++)
            parameters.Add(names ? callback.Arguments[i].Scalar.AbiType + " argument" + i.ToString(CultureInfo.InvariantCulture) : callback.Arguments[i].Scalar.AbiType);
        parameters.Add(names ? "nint data" : "nint");
        return string.Join(", ", parameters);
    }

    private static string RenderArgument(Scalar scalar, int index, NullableAnnotation nullable)
    {
        var raw = "argument" + index.ToString(CultureInfo.InvariantCulture);
        if (scalar.ClrType == "bool")
            return raw + " != 0";
        if (!scalar.IsString)
            return raw;
        return "(global::System.Runtime.InteropServices.Marshal.PtrToStringUTF8(" + raw + ")" +
            (nullable == NullableAnnotation.Annotated ? "" : " ?? global::System.String.Empty") + ")";
    }

    private static bool TryResolveLookup(ITypeSymbol? sourceType, NativeTypeEntry? nativeEntry, string propertyName, out ITypeSymbol? result)
    {
        result = null;
        if (nativeEntry is { Kind: NativeTypeKind.Projection, ModelProperties: { } modelProps })
        {
            foreach (var p in modelProps)
            {
                if (string.Equals(p.NativeName, propertyName, StringComparison.Ordinal))
                {
                    if (TryInferScalar(p.TypeSymbol, out _))
                    {
                        result = p.TypeSymbol;
                        return true;
                    }
                    return false;
                }
            }
        }
        if (sourceType is null)
            return false;
        var getterName = "Get" + ToPascalCase(propertyName);
        var members = new List<ITypeSymbol>();
        var invalid = false;
        for (var type = sourceType as INamedTypeSymbol; type != null; type = type.BaseType)
        {
            foreach (var symbol in type.GetMembers(getterName))
            {
                if (symbol is not IMethodSymbol method || method.DeclaredAccessibility != Accessibility.Public || method.IsStatic ||
                    method.MethodKind != MethodKind.Ordinary || method.IsGenericMethod || method.ReturnsVoid ||
                    method.ReturnsByRef || method.ReturnsByRefReadonly || method.Parameters.Length != 0)
                {
                    invalid = true;
                    continue;
                }
                members.Add(method.ReturnType);
            }
        }
        foreach (var symbol in GetAllMembers(sourceType).OfType<IPropertySymbol>())
        {
            if (symbol.DeclaredAccessibility != Accessibility.Public || symbol.GetMethod == null || symbol.IsStatic)
                continue;
            foreach (var attribute in symbol.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() != AttributeName)
                    continue;
                var declaredName = attribute.ConstructorArguments.Length > 0
                    ? attribute.ConstructorArguments[0].Value as string
                    : attribute.NamedArguments.FirstOrDefault(a => a.Key == "NativeName").Value.Value as string
                      ?? ToKebabCase(symbol.Name);
                if (string.Equals(declaredName, propertyName, StringComparison.Ordinal))
                    members.Add(symbol.Type);
            }
        }
        var distinct = members.Where(type => TryInferScalar(type, out _))
            .Distinct<ITypeSymbol>(SymbolEqualityComparer.Default).ToArray();
        if (invalid || distinct.Length != 1 || members.Any(type => !TryInferScalar(type, out _)))
            return false;
        result = distinct[0];
        return true;
    }

    private static bool TryInferScalar(ITypeSymbol type, out Scalar scalar)
    {
        var native = type.SpecialType switch
        {
            SpecialType.System_String => "gchararray",
            SpecialType.System_Boolean => "gboolean",
            SpecialType.System_Int32 => "gint",
            SpecialType.System_UInt32 => "guint",
            SpecialType.System_Double => "gdouble",
            _ => null
        };
        if (native == null)
        {
            scalar = null!;
            return false;
        }
        TryNativeScalar(native, out scalar);
        if (scalar.IsString)
            scalar = new Scalar(scalar.NativeType, scalar.ClrType, scalar.AbiType, true,
                type.NullableAnnotation == NullableAnnotation.Annotated);
        return true;
    }

    private static string ToKebabCase(string value)
    {
        var result = new StringBuilder(value.Length + 8);
        for (var i = 0; i < value.Length; i++)
        {
            var character = value[i];
            if (char.IsUpper(character))
            {
                if (i > 0 && (char.IsLower(value[i - 1]) || char.IsDigit(value[i - 1]) ||
                    (i + 1 < value.Length && char.IsLower(value[i + 1]))))
                    result.Append('-');
                result.Append(char.ToLowerInvariant(character));
            }
            else
                result.Append(character);
        }
        return result.ToString();
    }

    private static IEnumerable<ISymbol> GetAllMembers(ITypeSymbol type)
    {
        for (var current = type as INamedTypeSymbol; current != null; current = current.BaseType)
            foreach (var member in current.GetMembers())
                yield return member;
    }

    private static bool TryNativeScalar(string? nativeType, out Scalar scalar)
    {
        scalar = nativeType switch
        {
            "gchararray" or "utf8" or "filename" => new Scalar(nativeType, "string", "nint", true, false),
            "gboolean" => new Scalar(nativeType, "bool", "int", false, false),
            "gint" => new Scalar(nativeType, "int", "int", false, false),
            "guint" => new Scalar(nativeType, "uint", "uint", false, false),
            "gdouble" => new Scalar(nativeType, "double", "double", false, false),
            _ => null!
        };
        return scalar != null;
    }

    private static bool TryClrScalar(ITypeSymbol type, Scalar native, out Scalar scalar)
    {
        scalar = native;
        var valid = native.ClrType switch
        {
            "string" => type.SpecialType == SpecialType.System_String,
            "bool" => type.SpecialType == SpecialType.System_Boolean,
            "int" => type.SpecialType == SpecialType.System_Int32,
            "uint" => type.SpecialType == SpecialType.System_UInt32,
            "double" => type.SpecialType == SpecialType.System_Double,
            _ => false
        };
        if (valid && native.IsString)
            scalar = new Scalar(native.NativeType, "string", "nint", true, type.NullableAnnotation == NullableAnnotation.Annotated);
        return valid;
    }

    private static bool IsSameSupportedType(ITypeSymbol type, Scalar scalar) => TryClrScalar(type, scalar, out _);

    private static bool IsValidConstant(string value, Scalar scalar)
    {
        if (scalar.IsString) return true;
        if (scalar.ClrType == "bool") return bool.TryParse(value, out _) || value == "0" || value == "1" || value == "yes" || value == "no";
        if (scalar.ClrType == "int") return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
        if (scalar.ClrType == "uint") return uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    private static string DefaultAbi(Scalar scalar) => scalar.IsString ? "0" : scalar.ClrType == "double" ? "0d" : "0";
    private static string ToPascalCase(string value)
    {
        var result = new StringBuilder(value.Length);
        var upper = true;
        foreach (var c in value)
        {
            if (!char.IsLetterOrDigit(c)) { upper = true; continue; }
            result.Append(upper ? char.ToUpperInvariant(c) : c);
            upper = false;
        }
        return result.ToString();
    }
    private static string Escape(string name) => Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(name) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None ? "@" + name : name;
    private static void Report(SourceProductionContext context, INamedTypeSymbol owner, string message) =>
        context.ReportDiagnostic(Diagnostic.Create(InvalidClosure, owner.Locations.FirstOrDefault() ?? Location.None, message));
}
