using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CampusLink.Core;

public sealed class SecureLanNode : IAsyncDisposable
{
    public const int DefaultPort = 5051;

    private readonly DeviceIdentity _identity;
    private readonly ConcurrentDictionary<string, TrustedPeer> _trusted = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SecureSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stopping = new();
    private TcpListener? _listener;
    private Task? _acceptTask;

    public SecureLanNode(DeviceIdentity identity) => _identity = identity;

    public event Action<TrustedPeer>? PeerConnected;
    public event Action<TrustedPeer>? PeerDisconnected;
    public event Func<TrustedPeer, WireMessage, Task>? MessageReceived;
    public event Action<string>? Error;

    public IReadOnlyCollection<TrustedPeer> TrustedPeers => _trusted.Values.ToArray();
    public IReadOnlyCollection<string> ConnectedFingerprints => _sessions.Keys.ToArray();

    public void Trust(TrustedPeer peer)
    {
        var normalized = peer.Normalize();
        if (!normalized.IsValid) throw new ArgumentException("Invalid peer name, host, or fingerprint.", nameof(peer));
        if (string.Equals(normalized.Fingerprint, _identity.Fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("You cannot pair this device with itself.", nameof(peer));
        _trusted[normalized.Fingerprint] = normalized;
    }

    public async Task UntrustAsync(string fingerprint)
    {
        _trusted.TryRemove(fingerprint, out _);
        if (_sessions.TryRemove(fingerprint, out var session))
        {
            await session.DisposeAsync();
            PeerDisconnected?.Invoke(session.Peer);
        }
    }

    public void Start(int port = DefaultPort)
    {
        if (_listener is not null) throw new InvalidOperationException("Already listening.");
        _listener = new TcpListener(IPAddress.Any, port);
        _listener.Start();
        _acceptTask = AcceptLoopAsync(_stopping.Token);
    }

    public async Task ConnectAsync(TrustedPeer peer, int port = DefaultPort, CancellationToken cancellationToken = default)
    {
        var normalized = peer.Normalize();
        if (!_trusted.ContainsKey(normalized.Fingerprint))
            throw new InvalidOperationException("Pair with this device before connecting.");

        var addresses = await Dns.GetHostAddressesAsync(normalized.Host, cancellationToken);
        var candidates = addresses
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork ||
                        (a.AddressFamily == AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal))
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToArray();
        if (candidates.Length == 0) throw new SocketException((int)SocketError.HostNotFound);

        Exception? lastError = null;
        foreach (var address in candidates)
        {
            var client = new TcpClient(address.AddressFamily);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await client.ConnectAsync(address, port, timeout.Token);

                var stream = new SslStream(client.GetStream(), false,
                    (_, certificate, _, _) => HasFingerprint(certificate, normalized.Fingerprint));
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = normalized.Host,
                    ClientCertificates = new X509CertificateCollection { _identity.Certificate },
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, timeout.Token);
                RequireModernCipher(stream);
                _ = RegisterSessionAsync(new SecureSession(client, stream, normalized));
                return;
            }
            catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException or OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested) throw;
                lastError = ex;
                client.Dispose();
            }
        }

        throw new IOException($"Could not securely connect to {normalized.Name}.", lastError);
    }

    public Task SendAsync(string peerFingerprint, WireMessage message, CancellationToken cancellationToken = default)
    {
        if (!_sessions.TryGetValue(peerFingerprint, out var session))
            throw new InvalidOperationException("Peer is not connected.");
        return session.SendAsync(message, cancellationToken);
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(cancellationToken); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            _ = HandleIncomingAsync(client, cancellationToken);
        }
    }

    private async Task HandleIncomingAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
                var stream = new SslStream(client.GetStream(), false,
                    (_, certificate, _, _) => FindTrusted(certificate) is not null);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _identity.Certificate,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, timeout.Token);
                RequireModernCipher(stream);
                var peer = FindTrusted(stream.RemoteCertificate)
                    ?? throw new AuthenticationException("Unknown peer identity.");
                await RegisterSessionAsync(new SecureSession(client, stream, peer));
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException or SocketException)
        {
            client.Dispose();
            if (!cancellationToken.IsCancellationRequested) Error?.Invoke($"Incoming connection rejected: {ex.Message}");
        }
    }

    private async Task RegisterSessionAsync(SecureSession session)
    {
        if (!_trusted.ContainsKey(session.Peer.Fingerprint))
        {
            await session.DisposeAsync();
            return;
        }
        if (_sessions.TryRemove(session.Peer.Fingerprint, out var previous))
            await previous.DisposeAsync();
        _sessions[session.Peer.Fingerprint] = session;
        if (!_trusted.ContainsKey(session.Peer.Fingerprint))
        {
            _sessions.TryRemove(session.Peer.Fingerprint, out _);
            await session.DisposeAsync();
            return;
        }
        PeerConnected?.Invoke(session.Peer);
        try
        {
            while (_trusted.ContainsKey(session.Peer.Fingerprint) &&
                   await session.ReadAsync(_stopping.Token) is { } message)
                if (MessageReceived is { } handler)
                    await handler(session.Peer, message);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_stopping.IsCancellationRequested) Error?.Invoke($"Connection to {session.Peer.Name} ended: {ex.Message}");
        }
        finally
        {
            if (_sessions.TryGetValue(session.Peer.Fingerprint, out var current) && ReferenceEquals(current, session))
            {
                _sessions.TryRemove(session.Peer.Fingerprint, out _);
                PeerDisconnected?.Invoke(session.Peer);
            }
            await session.DisposeAsync();
        }
    }

    private TrustedPeer? FindTrusted(X509Certificate? certificate)
    {
        if (certificate is null) return null;
        var fingerprint = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
        return _trusted.TryGetValue(fingerprint, out var peer) ? peer : null;
    }

    private static bool HasFingerprint(X509Certificate? certificate, string expected)
    {
        if (certificate is null) return false;
        var actual = SHA256.HashData(certificate.GetRawCertData());
        return CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expected));
    }

    private static void RequireModernCipher(SslStream stream)
    {
        var cipher = stream.NegotiatedCipherSuite.ToString();
        var authenticatedEncryption = cipher.Contains("_GCM_", StringComparison.Ordinal) ||
                                      cipher.Contains("CHACHA20_POLY1305", StringComparison.Ordinal);
        var forwardSecret = stream.SslProtocol == SslProtocols.Tls13 ||
                            (stream.SslProtocol == SslProtocols.Tls12 && cipher.StartsWith("TLS_ECDHE_", StringComparison.Ordinal));
        if (!stream.IsEncrypted || !stream.IsSigned || !authenticatedEncryption || !forwardSecret)
            throw new AuthenticationException("The connection did not negotiate an approved cipher.");
    }

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        _listener?.Stop();
        if (_acceptTask is not null) await _acceptTask;
        foreach (var session in _sessions.Values) await session.DisposeAsync();
        _stopping.Dispose();
    }
}
