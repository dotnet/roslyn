// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System.Linq;
using System.Threading;

namespace Microsoft.CodeAnalysis.Shared.Extensions;

internal static partial class IParameterSymbolExtensions
{
    public static bool IsRefOrOut(this IParameterSymbol symbol)
    {
        switch (symbol.RefKind)
        {
            case RefKind.Ref:
            case RefKind.Out:
                return true;
            default:
                return false;
        }
    }

#if !OLDER_ROSLYN
    public static IPropertySymbol? GetAssociatedSynthesizedRecordProperty(this IParameterSymbol parameter)
    {
        if (parameter.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor)
        {
            foreach (var member in constructor.ContainingType.GetMembers(parameter.Name))
            {
                if (member is IPropertySymbol property && SymbolEqualityComparer.Default.Equals(parameter, property.AssociatedSymbol))
                {
                    return property;
                }
            }
        }

        return null;
    }
#endif

    public static bool IsPrimaryConstructor(this IParameterSymbol parameter, CancellationToken cancellationToken)
    {
        if (parameter is
            {
                ContainingSymbol: IMethodSymbol
                {
                    MethodKind: MethodKind.Constructor,
                    DeclaringSyntaxReferences: [var constructorReference, ..],
                    ContainingType: { } containingType,
                } constructor,
            })
        {
            var constructorSyntax = constructorReference.GetSyntax(cancellationToken);
            return containingType.DeclaringSyntaxReferences.Any(static (r, arg) => r.GetSyntax(arg.cancellationToken) == arg.constructorSyntax, (constructorSyntax, cancellationToken));
        }

        return false;
    }
}
