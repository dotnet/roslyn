// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using Microsoft.CodeAnalysis.Collections;
using Microsoft.CodeAnalysis.PooledObjects;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.CSharp.Symbols
{
    internal abstract partial class NamespaceSymbol
    {
        /// <summary>
        /// The types of a namespace that might contain extensions, indexed by the names of their members.
        /// </summary>
        /// <remarks>
        /// Extension lookup asks every imported namespace for every name, and almost all of these lookups find nothing.
        /// The index avoids visiting (and for metadata, loading the members of) all types for each of them.
        /// It only narrows down the types to visit: whether a type has a matching extension
        /// is up to <see cref="NamedTypeSymbol.GetAllExtensionMembers"/>.
        /// </remarks>
        private sealed class ExtensionContainerIndex
        {
            private static readonly ExtensionContainerIndex s_empty = new ExtensionContainerIndex(ImmutableArray<NamedTypeSymbol>.Empty);

            private readonly ImmutableArray<NamedTypeSymbol> _containers;

            /// <summary>
            /// Not modified after it was assigned, because symbols are used by multiple threads.
            /// </summary>
            private Dictionary<string, OneOrMany<NamedTypeSymbol>>? _lazyContainersByMemberName;

            private ExtensionContainerIndex(ImmutableArray<NamedTypeSymbol> containers)
            {
                _containers = containers;
            }

            public static ExtensionContainerIndex Create(ImmutableArray<NamedTypeSymbol> containers)
            {
                Debug.Assert(containers.All(static t => t.MightContainExtensions));
                return containers.IsEmpty ? s_empty : new ExtensionContainerIndex(containers);
            }

            /// <summary>
            /// Returns all types that contain extensions with one of the given names, and possibly others.
            /// The types are always in the same relative order. If <paramref name="name"/> is null, all types are returned.
            /// </summary>
            public OneOrMany<NamedTypeSymbol> GetContainers(string? name, string? alternativeName)
            {
                Debug.Assert(name is not null || alternativeName is null);

                if (name is null || _containers.IsEmpty)
                {
                    return OneOrMany.Create(_containers);
                }

                var containers = getContainers(name);
                if (alternativeName is null)
                {
                    return containers;
                }

                var alternativeContainers = getContainers(alternativeName);
                if (alternativeContainers.IsEmpty)
                {
                    return containers;
                }

                // Merging the two lists in the original order isn't worth it, because alternative names are rare.
                return containers.IsEmpty ? alternativeContainers : OneOrMany.Create(_containers);

                OneOrMany<NamedTypeSymbol> getContainers(string name)
                {
                    var containersByMemberName = _lazyContainersByMemberName
                        ?? InterlockedOperations.Initialize(ref _lazyContainersByMemberName, CreateContainersByMemberName(_containers));

                    return containersByMemberName.TryGetValue(name, out var result) ? result : OneOrMany<NamedTypeSymbol>.Empty;
                }
            }

            private static Dictionary<string, OneOrMany<NamedTypeSymbol>> CreateContainersByMemberName(ImmutableArray<NamedTypeSymbol> containers)
            {
                var names = PooledHashSet<string>.GetInstance();
                var builder = PooledDictionary<string, object>.GetInstance();

                foreach (var container in containers)
                {
                    names.Clear();
                    container.AddPossibleExtensionMemberNames(names);

                    foreach (var name in names)
                    {
                        ImmutableArrayExtensions.AddToMultiValueDictionaryBuilder(builder, name, container);
                    }
                }

                var result = new Dictionary<string, OneOrMany<NamedTypeSymbol>>(builder.Count);
                foreach (var (name, containerOrBuilder) in builder)
                {
                    result.Add(name, containerOrBuilder is ArrayBuilder<NamedTypeSymbol> arrayBuilder
                        ? OneOrMany.Create(arrayBuilder.ToImmutableAndFree())
                        : OneOrMany.Create((NamedTypeSymbol)containerOrBuilder));
                }

                builder.Free();
                names.Free();
                return result;
            }
        }
    }
}
