namespace CampusLink.Core;

public sealed record TrustedPeer(string Name, string Host, string Fingerprint)
{
    public TrustedPeer Normalize() => this with
    {
        Name = Name.Trim(),
        Host = Host.Trim(),
        Fingerprint = Fingerprint.Replace(":", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant()
    };

    public bool IsValid =>
        Name.Length is > 0 and <= 80 &&
        Host.Length is > 0 and <= 253 &&
        Uri.CheckHostName(Host) != UriHostNameType.Unknown &&
        Fingerprint.Length == 64 &&
        Fingerprint.All(Uri.IsHexDigit);
}
