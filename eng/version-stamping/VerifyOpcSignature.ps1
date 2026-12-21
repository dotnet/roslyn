param([string] $CommandsFile, [string] $OutputDirectory, [string] $EvidenceFile, [switch] $Hosted)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName WindowsBase
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Read-SafeXml([string] $Text) {
    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $settings.IgnoreWhitespace = $true
    $reader = [Xml.XmlReader]::Create([IO.StringReader]::new($Text.TrimStart([char]0xfeff)), $settings)
    $xml = [Xml.XmlDocument]::new()
    try { $xml.Load($reader) } finally { $reader.Dispose() }
    return ,$xml
}

function Read-RelationshipMap([string] $Text, [bool] $RemoveOrigin) {
    $map = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    if (!$Text) { return ,$map }
    $xml = Read-SafeXml $Text
    $root = $xml.DocumentElement
    if ($root.LocalName -cne 'Relationships' -or
        $root.NamespaceURI -cne 'http://schemas.openxmlformats.org/package/2006/relationships' -or
        @($root.Attributes | Where-Object Prefix -NE xmlns | Where-Object Name -NE xmlns).Count) {
        throw 'Invalid OPC relationships root.'
    }
    foreach ($node in $root.ChildNodes) {
        if ($node.NodeType -ne [Xml.XmlNodeType]::Element -or $node.LocalName -cne 'Relationship' -or
            $node.NamespaceURI -cne $root.NamespaceURI -or $node.HasChildNodes -or
            @($node.Attributes | Where-Object { $_.Name -cnotin @('Id','Type','Target','TargetMode') }).Count) {
            throw 'Invalid OPC relationship declaration.'
        }
        $id = $node.GetAttribute('Id')
        $type = $node.GetAttribute('Type')
        $target = $node.GetAttribute('Target')
        $mode = $node.GetAttribute('TargetMode')
        if (!$id -or !$type -or !$target -or $mode -cnotin @('', 'Internal', 'External')) {
            throw 'Invalid OPC relationship identity or mode.'
        }
        if ($type -ceq 'http://schemas.openxmlformats.org/package/2006/relationships/digital-signature/origin') {
            if (!$RemoveOrigin) { throw 'Re-signing an already signed baseline is not qualified.' }
            continue
        }
        if (!$mode) { $mode = 'Internal' }
        $map.Add($id, "$type`n$target`n$mode")
    }
    return ,$map
}

function Read-ContentTypes([string] $Text) {
    $map = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    $xml = Read-SafeXml $Text
    $root = $xml.DocumentElement
    if ($root.LocalName -cne 'Types' -or $root.NamespaceURI -cne 'http://schemas.openxmlformats.org/package/2006/content-types' -or
        @($root.Attributes | Where-Object Prefix -NE xmlns | Where-Object Name -NE xmlns).Count) {
        throw 'Invalid OPC content-types root.'
    }
    foreach ($node in $root.ChildNodes) {
        $kind = $node.LocalName
        if ($kind -ceq 'Default') { $key = 'Extension' }
        elseif ($kind -ceq 'Override') { $key = 'PartName' }
        else { throw 'Unsupported OPC content-type declaration.' }
        if ($node.NodeType -ne [Xml.XmlNodeType]::Element -or $node.NamespaceURI -cne $root.NamespaceURI -or
            $node.HasChildNodes -or @($node.Attributes | Where-Object { $_.Name -cnotin @($key, 'ContentType') }).Count) {
            throw 'Invalid OPC content-type attributes.'
        }
        $name = $node.GetAttribute($key)
        $type = $node.GetAttribute('ContentType')
        if (!$name -or !$type) { throw 'Empty OPC content-type declaration.' }
        $map.Add("$kind|$name", $type)
    }
    return ,$map
}

function Resolve-Relationship($Relationship) {
    if ($Relationship.TargetMode -ne [IO.Packaging.TargetMode]::Internal) {
        throw 'External OPC signature relationships are unsupported.'
    }
    return [IO.Packaging.PackUriHelper]::ResolvePartUri($Relationship.SourceUri, $Relationship.TargetUri)
}

function Get-OpcEvidence($Spec) {
    $hash = (Get-FileHash -LiteralPath $Spec.Archive -Algorithm SHA256).Hash
    if ($hash -cne $Spec.ArchiveHash) { throw 'OPC archive does not match its evidence request.' }
    $entries = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $texts = @{}
    $zip = [IO.Compression.ZipFile]::OpenRead($Spec.Archive)
    try {
        foreach ($entry in $zip.Entries) {
            if (!$entries.Add($entry.FullName)) { throw 'Duplicate signed-package entry.' }
            if ($entry.FullName -cin @('[Content_Types].xml', '_rels/.rels')) {
                $reader = [IO.StreamReader]::new($entry.Open())
                try { $texts[$entry.FullName] = $reader.ReadToEnd() } finally { $reader.Dispose() }
            }
        }
    } finally { $zip.Dispose() }
    $package = [IO.Packaging.Package]::Open($Spec.Archive, [IO.FileMode]::Open, [IO.FileAccess]::Read)
    $allowed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $certificates = @()
    $signers = @()
    try {
        $manager = [IO.Packaging.PackageDigitalSignatureManager]::new($package)
        if (!$manager.IsSigned -or $manager.VerifySignatures($false) -ne [IO.Packaging.VerifyResult]::Success) {
            throw 'The OPC package signature does not verify.'
        }
        $originType = 'http://schemas.openxmlformats.org/package/2006/relationships/digital-signature/origin'
        $signatureType = 'http://schemas.openxmlformats.org/package/2006/relationships/digital-signature/signature'
        $certificateType = 'http://schemas.openxmlformats.org/package/2006/relationships/digital-signature/certificate'
        $origins = @($package.GetRelationshipsByType($originType))
        if ($origins.Count -ne 1 -or (Resolve-Relationship $origins[0]) -ne $manager.SignatureOrigin) {
            throw 'The signature origin is not bound to the root relationship.'
        }
        [void]$allowed.Add($manager.SignatureOrigin.OriginalString.TrimStart('/'))
        $origin = $package.GetPart($manager.SignatureOrigin)
        if ($origin.ContentType -cne 'application/vnd.openxmlformats-package.digital-signature-origin') {
            throw 'Invalid signature-origin content type.'
        }
        $links = @($origin.GetRelationships())
        $signatureParts = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($link in $links) {
            if ($link.RelationshipType -cne $signatureType -or
                !$signatureParts.Add((Resolve-Relationship $link).OriginalString)) {
                throw 'Invalid or duplicate signature-origin edge.'
            }
        }
        if ($signatureParts.Count -ne $manager.Signatures.Count) { throw 'The signature-origin graph is incomplete.' }
        [void]$allowed.Add(([IO.Packaging.PackUriHelper]::GetRelationshipPartUri($origin.Uri)).OriginalString.TrimStart('/'))
        $signedParts = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($signature in $manager.Signatures) {
            $part = $signature.SignaturePart
            if (!$signatureParts.Contains($part.Uri.OriginalString) -or
                $part.ContentType -cne 'application/vnd.openxmlformats-package.digital-signature-xmlsignature+xml') {
                throw 'Unqualified OPC XML signature part.'
            }
            [void]$allowed.Add($part.Uri.OriginalString.TrimStart('/'))
            foreach ($uri in $signature.SignedParts) { [void]$signedParts.Add($uri.OriginalString) }
            $certificates += $signature.Signer
            $signers += $signature.Signer.Subject
            $certificateLinks = @($part.GetRelationships())
            if ($certificateLinks.Count -gt 1) { throw 'Ambiguous OPC signer-certificate relationship.' }
            foreach ($link in $certificateLinks) {
                if ($link.RelationshipType -cne $certificateType) { throw 'Unexpected signature-part relationship.' }
                $certificate = $package.GetPart((Resolve-Relationship $link))
                if ($certificate.ContentType -cne 'application/vnd.openxmlformats-package.digital-signature-certificate') {
                    throw 'Invalid certificate-part content type.'
                }
                $stream = $certificate.GetStream()
                $memory = [IO.MemoryStream]::new()
                try { $stream.CopyTo($memory); $encoded = $memory.ToArray() }
                finally { $memory.Dispose(); $stream.Dispose() }
                if ([Convert]::ToBase64String($encoded) -cne [Convert]::ToBase64String($signature.Signer.GetRawCertData())) {
                    throw 'The certificate part does not bind the package signer.'
                }
                [void]$allowed.Add($certificate.Uri.OriginalString.TrimStart('/'))
                [void]$allowed.Add(([IO.Packaging.PackUriHelper]::GetRelationshipPartUri($part.Uri)).OriginalString.TrimStart('/'))
            }
        }
        foreach ($part in $package.GetParts()) {
            if (![IO.Packaging.PackUriHelper]::IsRelationshipPartUri($part.Uri) -and
                !$allowed.Contains($part.Uri.OriginalString.TrimStart('/')) -and
                !$signedParts.Contains($part.Uri.OriginalString)) {
                throw "The OPC signature omits a payload part: $($part.Uri)"
            }
        }
    } finally { $package.Close() }
    foreach ($name in $allowed) {
        if (!$entries.Contains($name) -or $name -cin $Spec.BeforeEntries) {
            throw "Signature metadata is missing or replaces an original entry: $name"
        }
    }
    $beforeRelationships = Read-RelationshipMap $Spec.BeforeRelationships $false
    $afterRelationships = Read-RelationshipMap $texts['_rels/.rels'] $true
    if ($beforeRelationships.Count -ne $afterRelationships.Count) { throw 'Signing changed application relationship cardinality.' }
    foreach ($entry in $beforeRelationships.GetEnumerator()) {
        if (!$afterRelationships.ContainsKey($entry.Key) -or $afterRelationships[$entry.Key] -cne $entry.Value) {
            throw 'Signing changed an application relationship.'
        }
    }
    $metadata = @('[Content_Types].xml')
    if ($Spec.BeforeRelationships) { $metadata += '_rels/.rels' } else { [void]$allowed.Add('_rels/.rels') }
    $beforeTypes = Read-ContentTypes $Spec.BeforeContentTypes
    $afterTypes = Read-ContentTypes $texts['[Content_Types].xml']
    foreach ($entry in $beforeTypes.GetEnumerator()) {
        if (!$afterTypes.ContainsKey($entry.Key) -or $afterTypes[$entry.Key] -cne $entry.Value) {
            throw 'Signing changed an application content-type declaration.'
        }
        [void]$afterTypes.Remove($entry.Key)
    }
    $signatureContentTypes = @('application/vnd.openxmlformats-package.digital-signature-origin',
        'application/vnd.openxmlformats-package.digital-signature-xmlsignature+xml',
        'application/vnd.openxmlformats-package.digital-signature-certificate',
        'application/vnd.openxmlformats-package.relationships+xml')
    foreach ($entry in $afterTypes.GetEnumerator()) {
        $kind, $name = $entry.Key.Split('|', 2)
        if ($entry.Value -cnotin $signatureContentTypes) { throw 'Signing adds an unrelated content type.' }
        if ($kind -ceq 'Override') {
            if (!$allowed.Contains($name.TrimStart('/'))) { throw 'Unbound signature content-type override.' }
        } else {
            $uses = @($entries | Where-Object { [IO.Path]::GetExtension($_).TrimStart('.') -ceq $name })
            if (!$uses.Count -or @($uses | Where-Object { !$allowed.Contains($_) }).Count) {
                throw 'A signature content-type default affects an application entry.'
            }
        }
    }
    if ((Get-FileHash -LiteralPath $Spec.Archive -Algorithm SHA256).Hash -cne $hash) { throw 'OPC verification modified its input.' }
    return @{ ArchiveHash = $hash; SignatureEntries = @($allowed); MetadataEntries = $metadata
        Signers = $signers; Certificates = $certificates }
}

if ($Hosted) {
    if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'OPC signatures require the desktop packaging implementation.' }
    $spec = Get-Content -LiteralPath $CommandsFile -Raw | ConvertFrom-Json
    $evidence = Get-OpcEvidence $spec
    foreach ($certificate in $evidence.Certificates) {
        if ([IO.Packaging.PackageDigitalSignatureManager]::VerifyCertificate($certificate) -ne
            [Security.Cryptography.X509Certificates.X509ChainStatusFlags]::NoError) {
            throw "The OPC signer certificate is not trusted: $($certificate.Subject)"
        }
    }
    $evidence.Remove('Certificates')
    $evidence | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $EvidenceFile -Encoding UTF8
}
