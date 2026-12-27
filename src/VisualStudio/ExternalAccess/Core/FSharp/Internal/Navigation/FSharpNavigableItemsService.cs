// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Immutable;
using System.Composition;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.ExternalAccess.FSharp.GoToDefinition;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Navigation;

namespace Microsoft.CodeAnalysis.ExternalAccess.FSharp.Internal.Navigation;

[ExportLanguageService(typeof(INavigableItemsService), LanguageNames.FSharp), Shared]
[method: ImportingConstructor]
[method: Obsolete(MefConstruction.ImportingConstructorMessage, error: true)]
internal class FSharpNavigableItemsService([Import(AllowDefault = true)] IFSharpFindDefinitionService? service) : INavigableItemsService
{
    public async Task<ImmutableArray<INavigableItem>> GetNavigableItemsAsync(Document document, int position, CancellationToken cancellationToken)
    {
        if (service == null)
            return ImmutableArray<INavigableItem>.Empty;

        var items = await service.FindDefinitionsAsync(document, position, cancellationToken).ConfigureAwait(false);
        return items.SelectAsArray(x => (INavigableItem)new InternalFSharpNavigableItem(x));
    }

    public Task<ImmutableArray<INavigableItem>> GetNavigableItemsAsync(Document document, int position, bool forSymbolType, CancellationToken cancellationToken)
    {
        // F# finds the definition of the symbol itself. A caller asking for the type keeps only the items that are types.
        return GetNavigableItemsAsync(document, position, cancellationToken);
    }
}
