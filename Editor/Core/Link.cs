using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Jamroom
{
    public sealed class Message
    {
        public string Type;
        public JObj Head;
        public byte[] Body;
    }

    /// <summary>
    /// One encrypted, authenticated TCP connection. Each direction has its own AES-256-CBC and HMAC-SHA256 keys,
    /// derived from the invite secret and a fresh nonce from both ends (encrypt-then-MAC, with a frame counter
    /// under the MAC so frames cannot be replayed, dropped or reordered).
    ///
    /// Control messages always go out before bulk file data, so live edits stay quick during big transfers.
    /// </summary>
    public sealed class Link : IDisposable
    {
        public const int ChunkSize = 64 * 1024;
        const int MaxFrame = 32 * 1024 * 1024;
        const int MaxFirstFrame = 16 * 1024;
        static readonly byte[] Magic = Encoding.ASCII.GetBytes("JAMROOM1");
        static readonly byte[] Empty = new byte[0];

        readonly TcpClient tcp;
        readonly NetworkStream stream;
        readonly byte[] sendKey, sendMac, recvKey, recvMac;
        readonly Queue<Message> control = new Queue<Message>();
        readonly Queue<IEnumerator<Message>> bulk = new Queue<IEnumerator<Message>>();
        readonly object gate = new object();
        ulong sendCount, recvCount;
        bool authenticated;
        volatile bool closed;

        public bool Closed => closed;
        public long BytesSent, BytesReceived;

        public Link(TcpClient client, byte[] secret, bool isServer)
        {
            tcp = client;
            tcp.NoDelay = true;
            tcp.SendBufferSize = 128 * 1024;
            tcp.ReceiveTimeout = 10000;
            tcp.SendTimeout = 60000;
            stream = tcp.GetStream();

            var mine = ProjectPath.RandomBytes(32);
            stream.Write(Magic, 0, Magic.Length);
            stream.Write(mine, 0, mine.Length);
            var magic = ReadExact(Magic.Length);
            for (var i = 0; i < Magic.Length; i++)
                if (magic[i] != Magic[i]) throw new IOException("The other side is not a compatible Jamroom session");
            var theirs = ReadExact(32);

            var clientNonce = isServer ? theirs : mine;
            var serverNonce = isServer ? mine : theirs;
            sendKey = Derive(secret, isServer ? "s2c enc" : "c2s enc", clientNonce, serverNonce);
            sendMac = Derive(secret, isServer ? "s2c mac" : "c2s mac", clientNonce, serverNonce);
            recvKey = Derive(secret, isServer ? "c2s enc" : "s2c enc", clientNonce, serverNonce);
            recvMac = Derive(secret, isServer ? "c2s mac" : "s2c mac", clientNonce, serverNonce);
        }

        static byte[] Derive(byte[] secret, string label, byte[] a, byte[] b)
        {
            using (var h = new HMACSHA256(secret))
            {
                var l = Encoding.ASCII.GetBytes(label);
                var all = new byte[l.Length + a.Length + b.Length];
                Buffer.BlockCopy(l, 0, all, 0, l.Length);
                Buffer.BlockCopy(a, 0, all, l.Length, a.Length);
                Buffer.BlockCopy(b, 0, all, l.Length + a.Length, b.Length);
                return h.ComputeHash(all);
            }
        }

        public void StartSending() => new Thread(SendLoop) { IsBackground = true, Name = "Jamroom send" }.Start();

        public void Send(string type, JObj head = null, byte[] body = null)
        {
            head = head ?? new JObj();
            lock (gate)
            {
                if (closed) return;
                control.Enqueue(new Message { Type = type, Head = head, Body = body });
                Monitor.Pulse(gate);
            }
        }

        /// <summary>Queues a lazily produced run of messages, such as the chunks of one file.</summary>
        public void SendBulk(IEnumerable<Message> messages)
        {
            lock (gate)
            {
                if (closed) return;
                bulk.Enqueue(messages.GetEnumerator());
                Monitor.Pulse(gate);
            }
        }

        void SendLoop()
        {
            try
            {
                while (!closed)
                {
                    Message next = null;
                    IEnumerator<Message> source = null;
                    lock (gate)
                    {
                        if (control.Count == 0 && bulk.Count == 0) Monitor.Wait(gate, 4000);
                        if (closed) return;
                        if (control.Count > 0) next = control.Dequeue();
                        else if (bulk.Count > 0) source = bulk.Peek();
                        else next = new Message { Type = "ping", Head = new JObj() };
                    }
                    if (source != null)
                    {
                        if (source.MoveNext()) next = source.Current;
                        else
                        {
                            source.Dispose();
                            lock (gate) bulk.Dequeue();
                            continue;
                        }
                    }
                    WriteFrame(next);
                }
            }
            catch (Exception) { /* The reader notices the closed socket and reports the disconnect. */ }
            finally { Dispose(); }
        }

        void WriteFrame(Message m)
        {
            m.Head["t"] = m.Type;
            var head = Encoding.UTF8.GetBytes(Json.Write(m.Head));
            var body = m.Body ?? Empty;
            var plain = new byte[4 + head.Length + body.Length];
            PutInt(plain, 0, head.Length);
            Buffer.BlockCopy(head, 0, plain, 4, head.Length);
            Buffer.BlockCopy(body, 0, plain, 4 + head.Length, body.Length);

            using (var aes = Aes.Create())
            {
                aes.Key = sendKey;
                aes.GenerateIV();
                using (var enc = aes.CreateEncryptor())
                {
                    var cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
                    var size = 16 + cipher.Length + 32;
                    if (size > MaxFrame) throw new IOException("Message is too large");
                    var frame = new byte[4 + size];
                    PutInt(frame, 0, size);
                    Buffer.BlockCopy(aes.IV, 0, frame, 4, 16);
                    Buffer.BlockCopy(cipher, 0, frame, 20, cipher.Length);
                    var mac = Mac(sendMac, sendCount++, frame, 0, 20 + cipher.Length);
                    Buffer.BlockCopy(mac, 0, frame, 20 + cipher.Length, 32);
                    stream.Write(frame, 0, frame.Length);
                    BytesSent += frame.Length;
                }
            }
        }

        /// <summary>Blocks until the next message. Throws when the connection ends or a frame is not genuine.</summary>
        public Message Read()
        {
            while (true)
            {
                var lengthBytes = ReadExact(4);
                var size = GetInt(lengthBytes, 0);
                if (size < 64 || size > (authenticated ? MaxFrame : MaxFirstFrame)) throw new IOException("Bad frame");
                var frame = new byte[4 + size];
                Buffer.BlockCopy(lengthBytes, 0, frame, 0, 4);
                ReadExact(frame, 4, size);

                var mac = Mac(recvMac, recvCount++, frame, 0, frame.Length - 32);
                var diff = 0;
                for (var i = 0; i < 32; i++) diff |= mac[i] ^ frame[frame.Length - 32 + i];
                if (diff != 0) throw new CryptographicException("Wrong invite code");
                if (!authenticated)
                {
                    authenticated = true;
                    tcp.ReceiveTimeout = 25000; // The other side pings every 4 seconds.
                }
                BytesReceived += frame.Length;

                byte[] plain;
                using (var aes = Aes.Create())
                {
                    var iv = new byte[16];
                    Buffer.BlockCopy(frame, 4, iv, 0, 16);
                    using (var dec = aes.CreateDecryptor(recvKey, iv))
                        plain = dec.TransformFinalBlock(frame, 20, frame.Length - 52);
                }
                var headLength = GetInt(plain, 0);
                if (headLength < 0 || headLength > plain.Length - 4) throw new IOException("Bad frame");
                var head = Json.ParseObject(Encoding.UTF8.GetString(plain, 4, headLength));
                var type = head.Str("t");
                if (type == "ping") continue;
                var body = new byte[plain.Length - 4 - headLength];
                Buffer.BlockCopy(plain, 4 + headLength, body, 0, body.Length);
                return new Message { Type = type, Head = head, Body = body };
            }
        }

        static byte[] Mac(byte[] key, ulong count, byte[] data, int offset, int length)
        {
            using (var h = new HMACSHA256(key))
            {
                var c = new byte[8];
                for (var i = 0; i < 8; i++) c[i] = (byte)(count >> (8 * i));
                h.TransformBlock(c, 0, 8, c, 0);
                h.TransformFinalBlock(data, offset, length);
                return h.Hash;
            }
        }

        byte[] ReadExact(int count)
        {
            var b = new byte[count];
            ReadExact(b, 0, count);
            return b;
        }

        void ReadExact(byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                var n = stream.Read(buffer, offset, count);
                if (n <= 0) throw new EndOfStreamException("Connection closed");
                offset += n;
                count -= n;
            }
        }

        static void PutInt(byte[] b, int at, int v)
        {
            b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); b[at + 2] = (byte)(v >> 16); b[at + 3] = (byte)(v >> 24);
        }

        static int GetInt(byte[] b, int at) => b[at] | b[at + 1] << 8 | b[at + 2] << 16 | b[at + 3] << 24;

        public void Dispose()
        {
            lock (gate)
            {
                if (closed) return;
                closed = true;
                Monitor.PulseAll(gate);
            }
            try { tcp.Close(); } catch (Exception) { }
        }

        /// <summary>The chunks of a file, starting at an offset so interrupted transfers can resume.</summary>
        public static IEnumerable<Message> FileChunks(string absolute, string hash, long offset)
        {
            FileStream f;
            try { f = new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (IOException) { f = null; }
            catch (UnauthorizedAccessException) { f = null; }
            if (f == null)
            {
                yield return new Message { Type = "gone", Head = new JObj { ["h"] = hash } };
                yield break;
            }
            using (f)
            {
                f.Position = Math.Min(offset, f.Length);
                while (true)
                {
                    var at = f.Position;
                    var buffer = new byte[ChunkSize];
                    var n = f.Read(buffer, 0, buffer.Length);
                    if (n < buffer.Length) Array.Resize(ref buffer, n);
                    var last = n == 0 || f.Position >= f.Length;
                    yield return new Message
                    {
                        Type = "blob", Body = buffer, Head = new JObj { ["h"] = hash, ["o"] = at, ["last"] = last }
                    };
                    if (last) yield break;
                }
            }
        }
    }
}
