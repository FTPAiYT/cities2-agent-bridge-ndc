using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CitiesIIAgentBridge
{
    // Minimal HTTP/1.1 server on loopback. Requests are queued to the game's
    // main thread; the socket thread only reads and writes bytes.
    internal sealed class HttpBridge
    {
        private sealed class Pending
        {
            public string Command;
            public JObject Args;
            public string Response;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        private readonly int port;
        private readonly ConcurrentQueue<Pending> queue = new ConcurrentQueue<Pending>();
        private TcpListener listener;
        private Thread thread;
        private volatile bool running;

        public HttpBridge(int port) { this.port = port; }

        public void Start()
        {
            if (running) return;
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            running = true;
            thread = new Thread(AcceptLoop) { IsBackground = true, Name = "CS2HttpBridge" };
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            try { listener?.Stop(); } catch { }
            try { thread?.Join(1000); } catch { }
        }

        private void AcceptLoop()
        {
            while (running)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (SocketException) { if (!running) return; continue; }
                catch (ObjectDisposedException) { return; }
                ThreadPool.QueueUserWorkItem(_ => Serve(client));
            }
        }

        private void Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 20000;
                    client.SendTimeout = 60000;
                    NetworkStream stream = client.GetStream();
                    string head = ReadHead(stream);
                    string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    string[] first = lines[0].Split(' ');
                    string method = first.Length > 0 ? first[0] : "";
                    string path = first.Length > 1 ? first[1] : "/";
                    int length = 0;
                    foreach (string line in lines)
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            int.TryParse(line.Substring(15).Trim(), out length);
                    if (length < 0 || length > 1024 * 1024) throw new InvalidOperationException("body_too_large");
                    byte[] body = new byte[length];
                    ReadExact(stream, body, length);
                    string json = Encoding.UTF8.GetString(body);

                    if (method == "GET" && path == "/ping")
                    {
                        WriteResponse(stream, 200, "{\"ok\":true,\"result\":{\"pong\":true}}");
                        return;
                    }
                    if (method != "POST" || path != "/command")
                    {
                        WriteResponse(stream, 404, "{\"ok\":false,\"error\":\"not_found\"}");
                        return;
                    }

                    JObject request = string.IsNullOrWhiteSpace(json) ? new JObject() : JObject.Parse(json);
                    Pending pending = new Pending
                    {
                        Command = (string)request["command"],
                        Args = request["args"] as JObject ?? new JObject()
                    };
                    queue.Enqueue(pending);
                    if (!pending.Done.Wait(30000)) throw new TimeoutException("command_timeout");
                    WriteResponse(stream, 200, pending.Response);
                }
                catch (Exception e)
                {
                    try
                    {
                        NetworkStream stream = client.GetStream();
                        WriteResponse(stream, 500,
                            new JObject { ["ok"] = false, ["error"] = e.GetType().Name + ": " + e.Message }.ToString(Formatting.None));
                    }
                    catch { }
                }
            }
        }

        public void Pump(Func<string, JObject, JObject> dispatch)
        {
            for (int i = 0; i < 16; i++)
            {
                Pending pending;
                if (!queue.TryDequeue(out pending)) return;
                try
                {
                    JObject result = dispatch(pending.Command, pending.Args);
                    pending.Response = new JObject { ["ok"] = true, ["result"] = result }.ToString(Formatting.None);
                }
                catch (Exception e)
                {
                    pending.Response = new JObject
                    {
                        ["ok"] = false,
                        ["error"] = e.GetType().Name + ": " + e.Message
                    }.ToString(Formatting.None);
                }
                pending.Done.Set();
            }
        }

        private static string ReadHead(NetworkStream stream)
        {
            var buffer = new MemoryStream();
            int matched = 0;
            while (buffer.Length < 8192)
            {
                int b = stream.ReadByte();
                if (b < 0) throw new EndOfStreamException("http_head_eof");
                buffer.WriteByte((byte)b);
                if ((matched == 0 && b == '\r') || (matched == 1 && b == '\n') ||
                    (matched == 2 && b == '\r') || (matched == 3 && b == '\n'))
                {
                    matched++;
                    if (matched == 4) return Encoding.UTF8.GetString(buffer.ToArray());
                }
                else matched = b == '\r' ? 1 : 0;
            }
            throw new InvalidOperationException("http_head_too_large");
        }

        private static void ReadExact(NetworkStream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read <= 0) throw new EndOfStreamException("http_body_eof");
                offset += read;
            }
        }

        private static void WriteResponse(NetworkStream stream, int status, string body)
        {
            byte[] payload = Encoding.UTF8.GetBytes(body);
            string reason = status == 200 ? "OK" : status == 404 ? "Not Found" : "Internal Server Error";
            string head = "HTTP/1.1 " + status + " " + reason + "\r\n" +
                          "Content-Type: application/json; charset=utf-8\r\n" +
                          "Content-Length: " + payload.Length + "\r\n" +
                          "Connection: close\r\n\r\n";
            byte[] header = Encoding.ASCII.GetBytes(head);
            stream.Write(header, 0, header.Length);
            stream.Write(payload, 0, payload.Length);
            stream.Flush();
        }
    }
}
