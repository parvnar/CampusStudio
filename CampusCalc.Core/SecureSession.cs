using System.Buffers.Binary;
using System.Net.Sockets;
using System.Net.Security;
using System.Text.Json;

namespace CampusLink.Core;

public sealed class SecureSession : IAsyncDisposable
{
    private const int MaxFrameBytes = 1024 * 1024;
    private readonly SslStream _stream;
    private readonly TcpClient _client;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    internal SecureSession(TcpClient client, SslStream stream, TrustedPeer peer)
    {
        _client = client;
        _stream = stream;
        Peer = peer;
    }

    public TrustedPeer Peer { get; }

    public async Task SendAsync(WireMessage message, CancellationToken cancellationToken = default)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message);
        if (data.Length is 0 or > MaxFrameBytes)
            throw new InvalidDataException("Message exceeds the maximum frame size.");

        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await _stream.WriteAsync(header, cancellationToken);
            await _stream.WriteAsync(data, cancellationToken);
            await _stream.FlushAsync(cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<WireMessage?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var header = new byte[4];
        if (!await ReadExactlyOrEofAsync(header, cancellationToken)) return null;
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaxFrameBytes)
            throw new InvalidDataException("Invalid message length.");

        var data = new byte[length];
        await _stream.ReadExactlyAsync(data, cancellationToken);
        return JsonSerializer.Deserialize<WireMessage>(data)
            ?? throw new InvalidDataException("Invalid message payload.");
    }

    private async Task<bool> ReadExactlyOrEofAsync(byte[] buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await _stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
            if (count == 0)
            {
                if (read != 0) throw new EndOfStreamException("Incomplete message header.");
                return false;
            }
            read += count;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync();
        _client.Dispose();
        _sendLock.Dispose();
    }
}
