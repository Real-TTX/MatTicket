using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MimeKit;

namespace MatTicket.Tests.Integration;

/// <summary>A mail server of a few lines: keeps what it gets, does not know recipients that start with "unknown", and can be out of order.</summary>
public sealed class SmtpStub : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

    public SmtpStub()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public ConcurrentQueue<(string To, MimeMessage Message)> Mails { get; } = new();

    public volatile bool OutOfOrder;

    public void Dispose() => _listener.Stop();

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                _ = ServeAsync(await _listener.AcceptTcpClientAsync());
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Stopped.
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        using var reader = new StreamReader(client.GetStream(), System.Text.Encoding.Latin1);
        await using var writer = new StreamWriter(client.GetStream(), System.Text.Encoding.Latin1) { NewLine = "\r\n", AutoFlush = true };
        var to = "";
        await writer.WriteLineAsync("220 stub");
        while (await reader.ReadLineAsync() is { } line)
        {
            var command = line.ToUpperInvariant();
            if (command.StartsWith("RCPT"))
            {
                to = line[(line.IndexOf('<') + 1)..line.IndexOf('>')];
                await writer.WriteLineAsync(OutOfOrder ? "451 try again later" : to.StartsWith("unknown") ? "550 no such user" : "250 ok");
            }
            else if (command == "DATA")
            {
                await writer.WriteLineAsync("354 go on");
                using var raw = new MemoryStream();
                while (await reader.ReadLineAsync() is { } text && text != ".")
                {
                    raw.Write(System.Text.Encoding.Latin1.GetBytes((text.StartsWith("..") ? text[1..] : text) + "\r\n"));
                }

                raw.Position = 0;
                Mails.Enqueue((to, await MimeMessage.LoadAsync(raw)));
                await writer.WriteLineAsync("250 taken");
            }
            else if (command == "QUIT")
            {
                await writer.WriteLineAsync("221 bye");
                return;
            }
            else
            {
                await writer.WriteLineAsync("250 ok");
            }
        }
    }
}
