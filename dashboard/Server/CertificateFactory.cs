using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Phonemic.Server;

/// <summary>
/// The throwaway certificate the phone sees on first connection.
///
/// Two Windows rules shape this: SChannel will not serve TLS from a certificate whose key
/// lives only in memory (the handshake dies right after the server hello), and the app is not
/// allowed to write a new private-key container itself. A certificate that already sits in the
/// current user's store is fine on both counts, so it is created once - through PowerShell,
/// whose signed host may persist the key - and only read on every later start. That also means
/// the phone accepts the warning once instead of after every restart.
/// </summary>
public static class CertificateFactory
{
    private const string Subject = "CN=Phonemic";

    public static X509Certificate2 Load(string[] lanAddresses, Action<string>? log = null)
    {
        if (FromStore() is { } stored)
            return stored;

        log?.Invoke("[server] creating pairing certificate");

        if (CreateInProcess(lanAddresses) is { } created)
            return created;

        if (CreateThroughPowerShell(lanAddresses) is { } scripted)
            return scripted;

        // Nothing persisted: the server still starts, but phones may fail the TLS handshake.
        log?.Invoke("[server] warning: no stored certificate, HTTPS may not work");
        return Unusable(lanAddresses);
    }

    private static X509Certificate2? FromStore()
    {
        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates
                .Find(X509FindType.FindBySubjectDistinguishedName, Subject, validOnly: false)
                .OfType<X509Certificate2>()
                .Where(certificate => certificate.HasPrivateKey &&
                                      certificate.NotAfter > DateTime.Now.AddDays(7))
                .OrderByDescending(certificate => certificate.NotAfter)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Works when the host is allowed to persist keys; quietly fails otherwise.</summary>
    private static X509Certificate2? CreateInProcess(string[] lanAddresses)
    {
        try
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest(
                Subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            AddExtensions(request, lanAddresses);
            var certificate = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));

            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(certificate);
            return FromStore();
        }
        catch
        {
            return null;
        }
    }

    private static X509Certificate2? CreateThroughPowerShell(string[] lanAddresses)
    {
        try
        {
            var names = string.Join("&", new[] { "DNS=Phonemic", "DNS=localhost", "IPAddress=127.0.0.1" }
                .Concat(lanAddresses.Where(ip => IPAddress.TryParse(ip, out _))
                                    .Select(ip => "IPAddress=" + ip)));

            var script =
                "$ErrorActionPreference='Stop';" +
                "Get-ChildItem Cert:\\CurrentUser\\My | " +
                "Where-Object { $_.Subject -eq '" + Subject + "' } | " +
                "Remove-Item -Force -ErrorAction SilentlyContinue;" +
                "New-SelfSignedCertificate -Subject '" + Subject + "' " +
                "-CertStoreLocation Cert:\\CurrentUser\\My " +
                "-NotAfter (Get-Date).AddYears(2) " +
                "-TextExtension @('2.5.29.17={text}" + names + "') | Out-Null";

            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var argument in new[]
                     {
                         "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                         "-Command", script,
                     })
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start);
            if (process is null)
                return null;
            if (!process.WaitForExit(60_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            return FromStore();
        }
        catch
        {
            return null;
        }
    }

    private static X509Certificate2 Unusable(string[] lanAddresses)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            Subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        AddExtensions(request, lanAddresses);
        return request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
    }

    private static void AddExtensions(CertificateRequest request, string[] lanAddresses)
    {
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("Phonemic");
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        foreach (var ip in lanAddresses)
        {
            if (IPAddress.TryParse(ip, out var address))
                names.AddIpAddress(address);
        }

        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: false));
    }
}
