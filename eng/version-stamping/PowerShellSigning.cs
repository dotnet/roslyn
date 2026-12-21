// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

internal static class PowerShellSigning
{
    public static bool IsSignatureOnlyChange(byte[] content, string originalHash)
    {
        var encoding = content.AsSpan().StartsWith(Encoding.Unicode.Preamble)
            || (content.Length > 2 && content[1] == 0) ? Encoding.Unicode : Encoding.UTF8;
        string text = encoding.GetString(content);
        const string begin = "# SIG # Begin signature block";
        const string end = "# SIG # End signature block";
        int offset = text.IndexOf(begin, StringComparison.Ordinal);
        if (offset < 0 || (offset > 0 && text[offset - 1] != '\n')
            || text.IndexOf(begin, offset + begin.Length, StringComparison.Ordinal) >= 0
            || !(text.EndsWith(end, StringComparison.Ordinal)
                || text.EndsWith(end + "\r\n", StringComparison.Ordinal)
                || text.EndsWith(end + "\n", StringComparison.Ordinal)))
        {
            return false;
        }

        int prefixLength = encoding.GetByteCount(text.AsSpan(0, offset));
        bool matches = false;
        foreach (string separator in new[] { "", "\r\n", "\n" })
        {
            byte[] suffix = encoding.GetBytes(separator);
            if (content.AsSpan(0, prefixLength).EndsWith(suffix)
                && Convert.ToHexString(SHA256.HashData(content.AsSpan(0, prefixLength - suffix.Length))) == originalHash)
            {
                matches = true;
                break;
            }
        }
        if (!matches)
        {
            return false;
        }

        VerifyAuthenticode(content);
        return true;
    }

    private static void VerifyAuthenticode(byte[] content)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("PowerShell Authenticode verification requires Windows.");
        }

        string path = Path.Combine(Path.GetTempPath(), "versionstamp-" + Guid.NewGuid().ToString("N") + ".ps1");
        try
        {
            File.WriteAllBytes(path, content);
            // The Windows trust provider binds the script bytes and validates the certificate
            // chain. A valid CMS signature alone does not bind its digest to this script.
            string command = $$"""
                $ErrorActionPreference = 'Stop'
                $signature = Get-AuthenticodeSignature -LiteralPath '{{path.Replace("'", "''", StringComparison.Ordinal)}}'
                if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode') {
                    throw "PowerShell signature is $($signature.Status): $($signature.StatusMessage)"
                }
                $signature.SignerCertificate.Subject
                """;
            var start = new ProcessStartInfo(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-EncodedCommand");
            start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(command)));
            start.Environment["PSModulePath"] = Path.Combine(Path.GetDirectoryName(start.FileName)!, "Modules");
            using var process = Process.Start(start) ?? throw new IOException("Cannot start PowerShell signature verification.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(120_000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                throw new TimeoutException("PowerShell signature verification timed out.");
            }
            string subject = output.GetAwaiter().GetResult().Trim();
            string errors = error.GetAwaiter().GetResult();
            if (process.ExitCode != 0 || subject.Length == 0)
            {
                throw new InvalidDataException($"PowerShell Authenticode verification failed: {errors}");
            }
            Console.WriteLine($"POWERSHELL_AUTHENTICODE Valid {subject}");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
