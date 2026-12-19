namespace CraftHost.Tests;

/// <summary>Минимальный локальный SOCKS5-прокси (без авторизации) для проверки работы Telegram-бота через прокси.</summary>
internal sealed class FakeSocks5Proxy : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _connections;

    public int Port { get; }
    public int Connections => Volatile.Read(ref _connections);

    public FakeSocks5Proxy()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            Interlocked.Increment(ref _connections);
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private static async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();

                // Приветствие: VER, NMETHODS, METHODS.
                byte[] greeting = new byte[2];
                await stream.ReadExactlyAsync(greeting).ConfigureAwait(false);
                if (greeting[0] != 5) return;
                byte[] methods = new byte[greeting[1]];
                await stream.ReadExactlyAsync(methods).ConfigureAwait(false);
                await stream.WriteAsync(new byte[] { 5, 0 }).ConfigureAwait(false); // выбран метод «без авторизации»

                // Запрос CONNECT: VER, CMD, RSV, ATYP.
                byte[] request = new byte[4];
                await stream.ReadExactlyAsync(request).ConfigureAwait(false);
                if (request[0] != 5 || request[1] != 1) return;

                string host;
                if (request[3] == 1)
                {
                    byte[] address = new byte[4];
                    await stream.ReadExactlyAsync(address).ConfigureAwait(false);
                    host = new IPAddress(address).ToString();
                }
                else if (request[3] == 3)
                {
                    int length = stream.ReadByte();
                    if (length <= 0) return;
                    byte[] name = new byte[length];
                    await stream.ReadExactlyAsync(name).ConfigureAwait(false);
                    host = Encoding.ASCII.GetString(name);
                }
                else
                {
                    return;
                }

                byte[] portBytes = new byte[2];
                await stream.ReadExactlyAsync(portBytes).ConfigureAwait(false);
                int port = (portBytes[0] << 8) | portBytes[1];

                using var upstream = new TcpClient();
                await upstream.ConnectAsync(host, port).ConfigureAwait(false);
                await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }).ConfigureAwait(false);

                NetworkStream upstreamStream = upstream.GetStream();
                Task toUpstream = stream.CopyToAsync(upstreamStream);
                Task toClient = upstreamStream.CopyToAsync(stream);
                await Task.WhenAll(toUpstream, toClient).ConfigureAwait(false);
            }
            catch
            {
                // Соединение закрыто клиентом/сервером — нормально для теста.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
