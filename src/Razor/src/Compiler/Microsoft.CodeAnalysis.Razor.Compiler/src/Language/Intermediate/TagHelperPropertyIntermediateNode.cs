// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.AspNetCore.Razor.Language.Intermediate;

public sealed class TagHelperPropertyIntermediateNode : IntermediateNode
{
    private readonly TagHelperAttributeMatch _match;

    public required string AttributeName { get; init; }
    public required AttributeStructure AttributeStructure { get; init; }

    public SourceSpan? OriginalAttributeSpan { get; init; }

    // Shared by the bindings for one source attribute so component lowering can restore
    // its original unbound value if none of those bindings belongs to the selected component.
    internal TagHelperHtmlAttributeIntermediateNode? UnboundAttribute { get; init; }

    public bool IsIndexerNameMatch => _match.IsIndexerMatch;

    public BoundAttributeDescriptor BoundAttribute => _match.Attribute;
    public TagHelperDescriptor TagHelper => BoundAttribute.Parent;

    public override IntermediateNodeCollection Children { get => field ??= []; }

    internal TagHelperPropertyIntermediateNode(TagHelperAttributeMatch match)
    {
        _match = match;
    }

    public override void Accept(IntermediateNodeVisitor visitor)
        => visitor.VisitTagHelperProperty(this);

    protected override IntermediateNode CloneNode()
        => new TagHelperPropertyIntermediateNode(_match)
        {
            AttributeName = AttributeName,
            AttributeStructure = AttributeStructure,
            OriginalAttributeSpan = OriginalAttributeSpan,
            IsSynthesizedHelper = IsSynthesizedHelper,
        };

    public override void FormatNode(IntermediateNodeFormatter formatter)
    {
        formatter.WriteContent(AttributeName);

        formatter.WriteProperty(nameof(AttributeName), AttributeName);
        formatter.WriteProperty(nameof(AttributeStructure), AttributeStructure.ToString());
        formatter.WriteProperty(nameof(BoundAttribute), BoundAttribute.DisplayName);
        formatter.WriteProperty(nameof(IsIndexerNameMatch), IsIndexerNameMatch.ToString());
        formatter.WriteProperty(nameof(TagHelper), TagHelper.DisplayName);
    }
}
