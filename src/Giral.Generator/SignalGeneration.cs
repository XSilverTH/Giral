using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace Giral.Generator;

public sealed partial class ViewGenerator
{
    private static bool GenerateSignals(SourceProductionContext context, INamedTypeSymbol view, Compilation compilation, NativeTypeCatalog nativeCatalog, XElement root, List<string> emitted)
    {
        var objects = new Dictionary<string, ResolvedObjectType>(StringComparer.Ordinal);
        foreach (var element in root.DescendantsAndSelf().Where(e => e.Name.LocalName == "object"))
        {
            var id = (string?)element.Attribute("id");
            if (!string.IsNullOrEmpty(id) && TryResolveObjectType(element, compilation, nativeCatalog, out var resolved))
                objects[id!] = resolved;
        }

        var success = true;
        foreach (var element in root.DescendantsAndSelf())
        {
            if (element.Name.LocalName != "signal")
                continue;

            var owner = element.Parent;
            var id = (string?)owner?.Attribute("id");
            var handlerName = (string?)element.Attribute("handler");
            if (owner?.Name.LocalName != "object" || string.IsNullOrEmpty(id) || string.IsNullOrEmpty(handlerName) || !objects.TryGetValue(id!, out var emitter))
            {
                ReportUnsupported(context, view, "signal", id);
                success = false;
                continue;
            }

            var signalName = (string?)element.Attribute("name");
            var detail = (string?)element.Attribute("detail");
            if (signalName != null)
            {
                var separator = signalName.IndexOf("::", StringComparison.Ordinal);
                if (separator >= 0)
                {
                    if (separator == 0 || separator + 2 == signalName.Length || detail != null)
                    {
                        ReportUnsupported(context, view, "signal detail '" + signalName + "'", id);
                        success = false;
                        continue;
                    }
                    detail = signalName.Substring(separator + 2);
                    signalName = signalName.Substring(0, separator);
                }
            }
            if (string.IsNullOrEmpty(signalName) || !TryResolveSignal(emitter, signalName!, out var descriptorContainerType, out var descriptorMemberName, out var descriptorKind, out var descriptorSender, out var signalArgs, out var returnType))
            {
                ReportUnsupported(context, view, "signal '" + (signalName ?? "(missing name)") + "' (no unique public Gir descriptor)", id);
                success = false;
                continue;
            }

            var peerId = (string?)element.Attribute("object");
            ResolvedObjectType? peerResolved = null;
            if (peerId is not null)
            {
                if (!objects.TryGetValue(peerId, out var foundPeer) || foundPeer.EffectiveSymbol is null)
                {
                    ReportUnsupported(context, view, "signal connect-object '" + peerId + "'", id);
                    success = false;
                    continue;
                }
                peerResolved = foundPeer;
            }
            var hasPeer = peerResolved.HasValue;
            var peerVariable = hasPeer ? "__giral_peer_" + emitted.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
            if (peerResolved.HasValue)
                emitted.Add("var " + peerVariable + " = GetObject<" + peerResolved.Value.TypeFullName + ">(builder, " + Literal(peerId!) + ");");
            var after = XmlBoolean((string?)element.Attribute("after"));
            var swappedAttribute = (string?)element.Attribute("swapped");
            var swapped = swappedAttribute is null ? hasPeer : XmlBoolean(swappedAttribute);
            if ((swapped && !hasPeer) || emitter.EffectiveSymbol is null ||
                !TryResolveHandler(compilation, view, handlerName!, descriptorKind, emitter.EffectiveSymbol, signalArgs, returnType,
                    peerResolved?.EffectiveSymbol, peerVariable, swapped, out var invocation, out var isAsync))
            {
                ReportUnsupported(context, view, "signal handler '" + handlerName + "' for '" + signalName + "'", id);
                success = false;
                continue;
            }

            var actualEmitterType = emitter.TypeFullName;
            var descriptorSenderType = descriptorSender!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var senderExpression = "(" + descriptorSenderType + ")GetObject<" + actualEmitterType + ">(builder, " + Literal(id!) + ")";
            var memberExpression = descriptorContainerType + "." + Escape(descriptorMemberName);
            var detailArg = detail == null ? "null" : Literal(detail);
            if (isAsync)
            {
                emitted.Add("ConnectSignalAsync(" + senderExpression + ", " + memberExpression + ", (sender, args, cancellationToken) => " + invocation + ", " + Bool(after) + ", " + detailArg + ");");
            }
            else if (descriptorKind == SignalDescriptorKind.Returning)
            {
                var fallback = signalName == "close-request" && returnType?.SpecialType == SpecialType.System_Boolean
                    ? "true" : "default!";
                emitted.Add("ConnectSignal(" + senderExpression + ", " + memberExpression + ", (sender, args) => " + invocation + ", " + fallback + ", " + Bool(after) + ", " + detailArg + ");");
            }
            else
            {
                emitted.Add("ConnectSignal(" + senderExpression + ", " + memberExpression + ", (sender, args) => " + invocation + ", " + Bool(after) + ", " + detailArg + ");");
            }
        }
        return success;
    }

    private static bool TryResolveSignal(ResolvedObjectType emitter, string signalName, out string descriptorContainerType, out string descriptorMemberName, out SignalDescriptorKind kind, out ITypeSymbol? sender, out ITypeSymbol? args, out ITypeSymbol? result)
    {
        descriptorContainerType = "";
        descriptorMemberName = "";
        sender = args = result = null;
        kind = SignalDescriptorKind.Void;
        var expectedName = ToPascalCase(signalName) + "Signal";
        var matches = new List<(ISymbol Member, INamedTypeSymbol Type, SignalDescriptorKind Kind)>();
        for (var type = emitter.EffectiveSymbol as INamedTypeSymbol; type != null; type = type.BaseType)
        {
            foreach (var member in type.GetMembers(expectedName))
            {
                if (member.DeclaredAccessibility != Microsoft.CodeAnalysis.Accessibility.Public || !member.IsStatic)
                    continue;
                ITypeSymbol? memberType = member switch
                {
                    IFieldSymbol field => field.Type,
                    IPropertySymbol property when property.GetMethod != null => property.Type,
                    _ => null
                };
                if (memberType is not INamedTypeSymbol named)
                    continue;
                var original = named.OriginalDefinition;
                if (original.ContainingNamespace.ToDisplayString() != "GObject")
                    continue;
                if (original.Name == "Signal" && (named.TypeArguments.Length == 1 || named.TypeArguments.Length == 2))
                    matches.Add((member, named, SignalDescriptorKind.Void));
                else if (original.Name == "ReturningSignal" && (named.TypeArguments.Length == 2 || named.TypeArguments.Length == 3))
                    matches.Add((member, named, SignalDescriptorKind.Returning));
            }
        }
        if (matches.Count == 1)
        {
            var descriptor = matches[0].Member;
            descriptorContainerType = descriptor.ContainingType!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            descriptorMemberName = descriptor.Name;
            kind = matches[0].Kind;
            var arguments = matches[0].Type.TypeArguments;
            sender = arguments[0];
            if (arguments.Length == (kind == SignalDescriptorKind.Void ? 2 : 3))
            {
                args = arguments[1];
                if (kind == SignalDescriptorKind.Returning)
                    result = arguments[2];
            }
            else if (kind == SignalDescriptorKind.Returning)
            {
                result = arguments[1];
            }
            return true;
        }

        if (matches.Count == 0 &&
            emitter.NativeEntry is { Kind: NativeTypeKind.Component, ComponentSignals: { } compSignals, ComponentSymbol: { } compSym } &&
            compSignals.Contains(signalName, StringComparer.Ordinal))
        {
            descriptorContainerType = compSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            descriptorMemberName = expectedName;
            kind = SignalDescriptorKind.Void;
            sender = compSym;
            return true;
        }

        return false;
    }

    private static bool TryResolveHandler(Compilation compilation, INamedTypeSymbol view, string name, SignalDescriptorKind kind, ITypeSymbol senderType, ITypeSymbol? argsType, ITypeSymbol? resultType, ITypeSymbol? peerType, string? peerVariable, bool swapped, out string invocation, out bool async)
    {
        invocation = "";
        async = false;
        var candidates = new List<(IMethodSymbol Method, bool IsAsync, string Call)>();
        foreach (var method in view.GetMembers(name).OfType<IMethodSymbol>())
        {
            if (method.IsStatic || method.MethodKind != MethodKind.Ordinary || method.IsGenericMethod ||
                method.ReturnsByRef || method.ReturnsByRefReadonly || method.Parameters.Any(p => p.RefKind != RefKind.None))
                continue;
            var parameters = method.Parameters;
            var taskType = method.ReturnType.ToDisplayString() is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask";
            if (kind == SignalDescriptorKind.Returning)
            {
                if (taskType || !SymbolEqualityComparer.Default.Equals(method.ReturnType, resultType))
                    continue;
                var call = BuildCall(method, parameters, senderType, argsType, null, peerType, peerVariable, swapped);
                if (call != null) candidates.Add((method, false, call));
            }
            else
            {
                if (method.ReturnsVoid && !method.IsAsync)
                {
                    var call = BuildCall(method, parameters, senderType, argsType, null, peerType, peerVariable, swapped);
                    if (call != null) candidates.Add((method, false, call));
                }
                else if (taskType)
                {
                    var cancellation = compilation.GetTypeByMetadataName("System.Threading.CancellationToken");
                    if (cancellation != null)
                    {
                        var call = BuildCall(method, parameters, senderType, argsType, cancellation, peerType, peerVariable, swapped);
                        if (call != null)
                            candidates.Add((method, true, method.ReturnType.Name == "ValueTask" ? call + ".AsTask()" : call));
                    }
                }
            }
        }
        if (candidates.Count != 1)
            return false;
        invocation = candidates[0].Call;
        async = candidates[0].IsAsync;
        return true;
    }

    private static string? BuildCall(IMethodSymbol method, ImmutableArray<IParameterSymbol> parameters,
        ITypeSymbol senderType, ITypeSymbol? argsType, ITypeSymbol? cancellationType, ITypeSymbol? peerType,
        string? peerVariable, bool swapped)
    {
        var arguments = new List<string>(parameters.Length);
        var takesToken = cancellationType is not null && parameters.Length != 0 &&
            SymbolEqualityComparer.Default.Equals(parameters[parameters.Length - 1].Type, cancellationType);
        var end = parameters.Length - (takesToken ? 1 : 0);
        var peerIndex = peerType is null ? -1 : swapped ? 0 : end - 1;
        if (peerType is not null && (peerIndex < 0 || peerIndex >= end ||
            !IsAssignable(peerType, parameters[peerIndex].Type)))
            return null;

        var takesSender = false;
        var takesPayload = false;
        for (var index = 0; index < end; index++)
        {
            var type = parameters[index].Type;
            string? value;
            if (index == peerIndex)
                value = peerVariable;
            else if (!takesSender && !takesPayload && IsAssignable(senderType, type))
            {
                takesSender = true;
                value = "sender";
            }
            else if (!takesPayload && (argsType is not null
                ? IsAssignable(argsType, type)
                : type.ToDisplayString() == "System.EventArgs"))
            {
                takesPayload = true;
                value = "args";
            }
            else
                return null;

            arguments.Add("(" + type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ")" + value);
        }

        if (takesToken)
            arguments.Add("cancellationToken");
        return "this." + Escape(method.Name) + "(" + string.Join(", ", arguments) + ")";
    }

    private static bool XmlBoolean(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) || value == "1";

    private static void ReportUnsupported(SourceProductionContext context, INamedTypeSymbol view, string declaration, string? id) =>
        context.ReportDiagnostic(Diagnostic.Create(UnsupportedCallback, view.Locations.FirstOrDefault() ?? Location.None, view.Name, declaration, id ?? "(unknown)"));

    private static string Bool(bool value) => value ? "true" : "false";

    private enum SignalDescriptorKind { Void, Returning }
}
