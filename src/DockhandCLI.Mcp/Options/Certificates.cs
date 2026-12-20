using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Tokens;

namespace DockhandCLI.Mcp.Options;

/// <summary>Loads PFX certificates configured as a path or as base64.</summary>
internal static class CertificateLoader
{
    public static X509Certificate2 Load(CertificateSettings settings, string name)
    {
        // Ephemeral key sets keep the private key in memory instead of writing it to the user profile; macOS
        // doesn't support them.
        var flags = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;

        X509Certificate2 certificate;
        if (!string.IsNullOrWhiteSpace(settings.Base64))
        {
            certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(settings.Base64), settings.Password, flags);
        }
        else if (!string.IsNullOrWhiteSpace(settings.Path))
        {
            certificate = X509CertificateLoader.LoadPkcs12FromFile(settings.Path, settings.Password, flags);
        }
        else
        {
            throw new InvalidOperationException($"{name} needs a Path or Base64 PFX.");
        }

        if (!certificate.HasPrivateKey)
        {
            throw new InvalidOperationException($"The {name} certificate has no private key.");
        }

        return certificate;
    }
}

/// <summary>Loads the PFX certificates configured for <see cref="OAuthCredentialsMode.Certificate"/>.</summary>
internal static class OAuthCertificates
{
    public static SigningCredentials SigningCredentials(CertificateSettings settings)
    {
        var certificate = CertificateLoader.Load(settings, "OAuth:Credentials:Signing");
        RequireKeyUsage(certificate, X509KeyUsageFlags.DigitalSignature, "Signing");
        return new SigningCredentials(new X509SecurityKey(certificate), SecurityAlgorithms.RsaSha256);
    }

    public static EncryptingCredentials EncryptionCredentials(CertificateSettings settings)
    {
        var certificate = CertificateLoader.Load(settings, "OAuth:Credentials:Encryption");
        RequireKeyUsage(certificate, X509KeyUsageFlags.KeyEncipherment, "Encryption");
        return new EncryptingCredentials(new X509SecurityKey(certificate), SecurityAlgorithms.RsaOAEP, SecurityAlgorithms.Aes256CbcHmacSha512);
    }

    // A certificate that restricts its key usages must allow the one it is used for.
    private static void RequireKeyUsage(X509Certificate2 certificate, X509KeyUsageFlags usage, string name)
    {
        var extensions = certificate.Extensions.OfType<X509KeyUsageExtension>().ToList();
        if (extensions.Count > 0 && !extensions.Exists(e => e.KeyUsages.HasFlag(usage)))
        {
            throw new InvalidOperationException($"The OAuth:Credentials:{name} certificate does not allow {usage}.");
        }
    }
}

internal static class DataProtectionSetup
{
    public static IServiceCollection AddMcpDataProtection(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(DataProtectionSettings.SectionName).Get<DataProtectionSettings>() ?? new();

        // Part of the key derivation, so it must be the same wherever the ring is read. Pinned so that moving the
        // content root (a new image layout) doesn't make the stored Dockhand tokens unreadable.
        var builder = services.AddDataProtection().SetApplicationName("DockhandCLI.Mcp");

        if (!string.IsNullOrWhiteSpace(settings.KeyRingPath))
        {
            builder.PersistKeysToFileSystem(new DirectoryInfo(settings.KeyRingPath));
        }

        if (settings.Certificate.IsConfigured)
        {
            // The certificate isn't in a certificate store, so reading the keys back needs it passed in too.
            var certificate = CertificateLoader.Load(settings.Certificate, "DataProtection:Certificate");
            builder.ProtectKeysWithCertificate(certificate);
            builder.UnprotectKeysWithAnyCertificate(certificate);
        }

        return services;
    }
}
