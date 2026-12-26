using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using UnityEngine;

namespace CupheadRemoteCoop.Net
{
    /// <summary>
    /// Low-latency Dual-Stack (IPv6 + IPv4) direct UDP transport with 900B MTU fragmentation.
    /// Supports fiber-to-fiber Public IPv6 direct play (zero VPN / zero relay latency!) as well as IPv4 LAN/VPN.
    /// </summary>
    public sealed class UdpTransport : ITransport
    {
        private const byte FrameHandshakeReq = 0x10;
        private const byte FrameHandshakeAck = 0x11;
        private const byte FrameBye = 0x12;
        private const byte FrameUnreliable = 0x20;
        private const byte FrameReliable = 0x21;
        private const byte FrameAck = 0x22;
        private const byte FrameReliableChunk = 0x23;

        private const int MaxChunkPayload = 900;
        private const float RetransmitInterval = 0.025f;
        private const int MaxRetries = 80;
        private const float HandshakeRetryInterval = 0.20f;
        private const float PeerTimeoutSeconds = 9.0f;

        private sealed class PendingReliable
        {
            public ushort Seq;
            public byte[] Frame;
            public float LastSendTime;
            public int Retries;
        }

        private sealed class ChunkAssembly
        {
            public byte[][] Parts;
            public int ReceivedCount;
            public int TotalBytes;
            public float CreatedAt;
        }

        private struct IncomingFrame
        {
            public byte[] Data;
            public IPEndPoint Sender;
        }

        private UdpClient _client;
        private bool _isDualStackSocket;
        private Thread _recvThread;
        private volatile bool _running;
        private IPEndPoint _remoteEndPoint;

        private readonly object _queueLock = new object();
        private readonly Queue<IncomingFrame> _incoming = new Queue<IncomingFrame>(256);

        private readonly List<PendingReliable> _pendingReliable = new List<PendingReliable>(64);
        private readonly HashSet<ushort> _recentRelSeqs = new HashSet<ushort>();
        private readonly Queue<ushort> _recentRelOrder = new Queue<ushort>();
        private readonly Dictionary<ushort, ChunkAssembly> _chunkAssemblies = new Dictionary<ushort, ChunkAssembly>();
        private ushort _nextReliableSeq = 1;
        private ushort _nextChunkMsgId = 1;

        private float _lastHandshakeSend;
        private float _handshakeStartTime;
        private float _lastReceiveTime;

        public TransportMode Mode { get { return TransportMode.DirectUdp; } }
        public bool IsActive { get; private set; }
        public bool IsHost { get; private set; }
        public bool IsConnected { get; private set; }
        public string StatusText { get; private set; }
        public string ConnectionDetail { get; private set; }
        public string RoomCode { get; private set; }
        public string DetectedPublicIPv6 { get; private set; }
        public string DetectedLanIPv4 { get; private set; }

        public event Action OnConnected;
        public event Action<string> OnDisconnected;
        public event Action<byte[], int> OnPacketReceived;

        public UdpTransport()
        {
            StatusText = "UDP 直连就绪";
            ConnectionDetail = "未连接";
            RoomCode = string.Empty;
            DetectedPublicIPv6 = string.Empty;
            DetectedLanIPv4 = string.Empty;
        }

        public bool StartHost(int port)
        {
            DisconnectInternal(false, null);
            RefreshLocalAddresses();

            try
            {
                // Prefer Dual-Stack IPv6+IPv4 socket so BOTH IPv6 direct friends and IPv4/VPN friends can connect to the same port!
                try
                {
                    UdpClient dual = new UdpClient(AddressFamily.InterNetworkV6);
                    // Windows Winsock2 IPV6_V6ONLY = 27 (enables IPv6 + IPv4 dual-stack on .NET 3.5)
                    dual.Client.SetSocketOption(SocketOptionLevel.IPv6, (SocketOptionName)27, 0);
                    dual.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                    _client = dual;
                    _isDualStackSocket = true;
                }
                catch
                {
                    _client = new UdpClient(port);
                    _isDualStackSocket = false;
                }

                ConfigureSocket(_client);
                IsHost = true;
                IsActive = true;
                IsConnected = false;

                if (!string.IsNullOrEmpty(DetectedPublicIPv6) && _isDualStackSocket)
                {
                    RoomCode = "[" + DetectedPublicIPv6 + "]:" + port;
                    ConnectionDetail = "IPv6+IPv4 双栈监听 :" + port;
                }
                else
                {
                    RoomCode = string.IsNullOrEmpty(DetectedLanIPv4) ? port.ToString() : (DetectedLanIPv4 + ":" + port);
                    ConnectionDetail = "IPv4 监听 :" + port;
                }

                StatusText = "UDP 房主已启动，等待好友直连";
                StartReceiveLoop();
                Plugin.Log.LogInfo("[UdpTransport] 开始监听端口 " + port + " (dualStack=" + _isDualStackSocket + ", ipv6=" + DetectedPublicIPv6 + ", ipv4=" + DetectedLanIPv4 + ")");
                return true;
            }
            catch (Exception ex)
            {
                StatusText = "UDP 端口绑定失败：" + ex.Message;
                Plugin.Log.LogError("[UdpTransport] StartHost 失败: " + ex);
                DisconnectInternal(false, null);
                return false;
            }
        }

        public bool ConnectTo(string hostAddress, int port)
        {
            DisconnectInternal(false, null);
            try
            {
                string raw = (hostAddress ?? string.Empty).Trim();
                string addrPart = raw;

                // Parse "[ipv6]:port"
                if (raw.StartsWith("["))
                {
                    int close = raw.IndexOf(']');
                    if (close > 1)
                    {
                        addrPart = raw.Substring(1, close - 1);
                        if (close + 2 < raw.Length && raw[close + 1] == ':')
                        {
                            int parsedPort;
                            if (int.TryParse(raw.Substring(close + 2), out parsedPort) && parsedPort >= 1024 && parsedPort <= 65535)
                            {
                                port = parsedPort;
                            }
                        }
                    }
                }
                else
                {
                    // Parse "ipv4:port" or "hostname:port" (single colon only; multiple colons = bare IPv6!)
                    int firstColon = raw.IndexOf(':');
                    int lastColon = raw.LastIndexOf(':');
                    if (firstColon > 0 && firstColon == lastColon && lastColon < raw.Length - 1)
                    {
                        int parsedPort;
                        if (int.TryParse(raw.Substring(lastColon + 1), out parsedPort) && parsedPort >= 1024 && parsedPort <= 65535)
                        {
                            port = parsedPort;
                            addrPart = raw.Substring(0, lastColon);
                        }
                    }
                }

                IPAddress ip;
                if (!IPAddress.TryParse(addrPart, out ip))
                {
                    IPAddress[] resolved = Dns.GetHostAddresses(addrPart);
                    ip = null;
                    for (int i = 0; i < resolved.Length; i++)
                    {
                        if (resolved[i].AddressFamily == AddressFamily.InterNetworkV6)
                        {
                            ip = resolved[i];
                            break;
                        }
                    }
                    if (ip == null)
                    {
                        for (int i = 0; i < resolved.Length; i++)
                        {
                            if (resolved[i].AddressFamily == AddressFamily.InterNetwork)
                            {
                                ip = resolved[i];
                                break;
                            }
                        }
                    }
                }

                if (ip == null)
                {
                    StatusText = "无法解析地址：" + hostAddress;
                    return false;
                }

                bool useV6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
                _remoteEndPoint = new IPEndPoint(ip, port);
                _client = useV6 ? new UdpClient(AddressFamily.InterNetworkV6) : new UdpClient(0);
                _isDualStackSocket = useV6;
                if (useV6)
                {
                    _client.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
                }
                ConfigureSocket(_client);

                IsHost = false;
                IsActive = true;
                IsConnected = false;
                RoomCode = useV6 ? ("[" + ip + "]:" + port) : (ip + ":" + port);
                StatusText = "正在直连 " + RoomCode + "...";
                ConnectionDetail = useV6 ? "IPv6 极速直连握手中" : "IPv4 UDP 握手中";
                _handshakeStartTime = Time.unscaledTime;
                _lastHandshakeSend = 0f;
                StartReceiveLoop();
                Plugin.Log.LogInfo("[UdpTransport] 正在直连 UDP (" + (useV6 ? "IPv6" : "IPv4") + "): " + RoomCode);
                return true;
            }
            catch (Exception ex)
            {
                StatusText = "UDP 连接失败：" + ex.Message;
                Plugin.Log.LogError("[UdpTransport] ConnectTo 失败: " + ex);
                DisconnectInternal(false, null);
                return false;
            }
        }

        public void RefreshLocalAddresses()
        {
            DetectedPublicIPv6 = string.Empty;
            DetectedLanIPv4 = string.Empty;
            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < nics.Length; i++)
                {
                    NetworkInterface nic = nics[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    IPInterfaceProperties props = nic.GetIPProperties();
                    foreach (UnicastIPAddressInformation uni in props.UnicastAddresses)
                    {
                        IPAddress addr = uni.Address;
                        if (addr.AddressFamily == AddressFamily.InterNetworkV6)
                        {
                            if (addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal || addr.IsIPv6Multicast || IPAddress.IsLoopback(addr)) continue;
                            byte[] b = addr.GetAddressBytes();
                            // Global unicast IPv6 starts with 2000::/3 (first byte 0x20..0x3F)
                            if (b.Length == 16 && (b[0] & 0xE0) == 0x20 && string.IsNullOrEmpty(DetectedPublicIPv6))
                            {
                                DetectedPublicIPv6 = addr.ToString();
                            }
                        }
                        else if (addr.AddressFamily == AddressFamily.InterNetwork)
                        {
                            if (IPAddress.IsLoopback(addr)) continue;
                            string s = addr.ToString();
                            if (s.StartsWith("169.254.")) continue;
                            if (string.IsNullOrEmpty(DetectedLanIPv4))
                            {
                                DetectedLanIPv4 = s;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static void ConfigureSocket(UdpClient udp)
        {
            try
            {
                udp.Client.ReceiveBufferSize = 512 * 1024;
                udp.Client.SendBufferSize = 512 * 1024;
                const int SIO_UDP_CONNRESET = -1744830452;
                udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0 }, null);
            }
            catch { }
        }

        private void StartReceiveLoop()
        {
            _running = true;
            _recvThread = new Thread(ReceiveLoop);
            _recvThread.IsBackground = true;
            _recvThread.Priority = System.Threading.ThreadPriority.AboveNormal;
            _recvThread.Name = "CupheadRemoteCoop-UDP";
            _recvThread.Start();
        }

        private void ReceiveLoop()
        {
            while (_running && _client != null)
            {
                try
                {
                    IPEndPoint ep = new IPEndPoint(_isDualStackSocket ? IPAddress.IPv6Any : IPAddress.Any, 0);
                    byte[] data = _client.Receive(ref ep);
                    if (data != null && data.Length > 0)
                    {
                        lock (_queueLock)
                        {
                            if (_incoming.Count < 1024)
                            {
                                _incoming.Enqueue(new IncomingFrame { Data = data, Sender = ep });
                            }
                        }
                    }
                }
                catch (SocketException)
                {
                    if (!_running) break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        public void Poll()
        {
            if (!IsActive) return;

            float now = Time.unscaledTime;

            if (!IsHost && !IsConnected)
            {
                if (now - _handshakeStartTime > 10.0f)
                {
                    DisconnectInternal(true, "UDP 直连超时，请检查 IP/端口/防火墙放行");
                    return;
                }
                if (now - _lastHandshakeSend >= HandshakeRetryInterval)
                {
                    _lastHandshakeSend = now;
                    SendRaw(new byte[] { FrameHandshakeReq });
                }
            }

            while (true)
            {
                IncomingFrame frame;
                lock (_queueLock)
                {
                    if (_incoming.Count == 0) break;
                    frame = _incoming.Dequeue();
                }
                ProcessFrame(frame.Data, frame.Sender, now);
            }

            if (IsConnected)
            {
                for (int i = _pendingReliable.Count - 1; i >= 0; i--)
                {
                    PendingReliable item = _pendingReliable[i];
                    if (now - item.LastSendTime >= RetransmitInterval)
                    {
                        if (item.Retries >= MaxRetries)
                        {
                            _pendingReliable.RemoveAt(i);
                            continue;
                        }
                        item.Retries++;
                        item.LastSendTime = now;
                        SendRaw(item.Frame);
                    }
                }

                if (_chunkAssemblies.Count > 0)
                {
                    List<ushort> stale = null;
                    foreach (KeyValuePair<ushort, ChunkAssembly> kv in _chunkAssemblies)
                    {
                        if (now - kv.Value.CreatedAt > 12f)
                        {
                            if (stale == null) stale = new List<ushort>();
                            stale.Add(kv.Key);
                        }
                    }
                    if (stale != null)
                    {
                        for (int i = 0; i < stale.Count; i++) _chunkAssemblies.Remove(stale[i]);
                    }
                }

                if (_lastReceiveTime > 0f && now - _lastReceiveTime > PeerTimeoutSeconds)
                {
                    if (IsHost)
                    {
                        _remoteEndPoint = null;
                        IsConnected = false;
                        _pendingReliable.Clear();
                        _chunkAssemblies.Clear();
                        StatusText = "对端心跳超时，等待重连";
                        if (OnDisconnected != null) OnDisconnected("UDP 对端超时离线");
                    }
                    else
                    {
                        DisconnectInternal(true, "UDP 连接已断开（超时）");
                    }
                }
            }
        }

        private static string FormatEndpointTag(IPEndPoint ep)
        {
            if (ep == null) return "UDP";
            bool isMappedV4 = ep.Address.AddressFamily == AddressFamily.InterNetworkV6 && ep.Address.ToString().StartsWith("::ffff:");
            bool isPureV6 = ep.Address.AddressFamily == AddressFamily.InterNetworkV6 && !isMappedV4;
            return isPureV6 ? "IPv6 直连 UDP" : "IPv4 直连 UDP";
        }

        private void ProcessFrame(byte[] data, IPEndPoint sender, float now)
        {
            byte kind = data[0];
            if (kind == FrameHandshakeReq && IsHost)
            {
                bool newlyConnected = !IsConnected || _remoteEndPoint == null || !_remoteEndPoint.Equals(sender);
                _remoteEndPoint = sender;
                _lastReceiveTime = now;
                SendRaw(new byte[] { FrameHandshakeAck });
                if (newlyConnected)
                {
                    _pendingReliable.Clear();
                    _recentRelSeqs.Clear();
                    _recentRelOrder.Clear();
                    _chunkAssemblies.Clear();
                    IsConnected = true;
                    StatusText = "UDP 已直连";
                    ConnectionDetail = FormatEndpointTag(sender) + " (" + sender + ")";
                    if (OnConnected != null) OnConnected();
                }
                return;
            }

            if (kind == FrameHandshakeAck && !IsHost)
            {
                _lastReceiveTime = now;
                if (!IsConnected)
                {
                    _remoteEndPoint = sender;
                    IsConnected = true;
                    StatusText = "UDP 已直连";
                    ConnectionDetail = FormatEndpointTag(sender) + " (" + sender + ")";
                    if (OnConnected != null) OnConnected();
                }
                return;
            }

            if (_remoteEndPoint == null || !sender.Equals(_remoteEndPoint))
            {
                return;
            }

            _lastReceiveTime = now;

            if (kind == FrameBye)
            {
                if (IsHost)
                {
                    _remoteEndPoint = null;
                    IsConnected = false;
                    _pendingReliable.Clear();
                    _chunkAssemblies.Clear();
                    StatusText = "好友已断开，继续等待连接";
                    if (OnDisconnected != null) OnDisconnected("好友已断开连接");
                }
                else
                {
                    DisconnectInternal(true, "房主已关闭连接");
                }
                return;
            }

            if (kind == FrameAck && data.Length >= 3)
            {
                ushort ackSeq = (ushort)(data[1] | (data[2] << 8));
                for (int i = _pendingReliable.Count - 1; i >= 0; i--)
                {
                    if (_pendingReliable[i].Seq == ackSeq)
                    {
                        _pendingReliable.RemoveAt(i);
                    }
                }
                return;
            }

            if (kind == FrameUnreliable && data.Length > 1)
            {
                byte[] payload = new byte[data.Length - 1];
                Buffer.BlockCopy(data, 1, payload, 0, payload.Length);
                if (OnPacketReceived != null) OnPacketReceived(payload, payload.Length);
                return;
            }

            if (kind == FrameReliable && data.Length > 3)
            {
                ushort seq = (ushort)(data[1] | (data[2] << 8));
                SendRaw(new byte[] { FrameAck, data[1], data[2] });
                if (IsDuplicateReliable(seq)) return;

                byte[] payload = new byte[data.Length - 3];
                Buffer.BlockCopy(data, 3, payload, 0, payload.Length);
                if (OnPacketReceived != null) OnPacketReceived(payload, payload.Length);
                return;
            }

            if (kind == FrameReliableChunk && data.Length > 7)
            {
                ushort seq = (ushort)(data[1] | (data[2] << 8));
                SendRaw(new byte[] { FrameAck, data[1], data[2] });
                if (IsDuplicateReliable(seq)) return;

                ushort msgId = (ushort)(data[3] | (data[4] << 8));
                byte chunkIdx = data[5];
                byte chunkCount = data[6];
                if (chunkCount == 0 || chunkIdx >= chunkCount) return;

                ChunkAssembly asm;
                if (!_chunkAssemblies.TryGetValue(msgId, out asm))
                {
                    asm = new ChunkAssembly
                    {
                        Parts = new byte[chunkCount][],
                        ReceivedCount = 0,
                        TotalBytes = 0,
                        CreatedAt = now
                    };
                    _chunkAssemblies[msgId] = asm;
                }

                if (asm.Parts.Length != chunkCount || asm.Parts[chunkIdx] != null) return;

                int partLen = data.Length - 7;
                byte[] part = new byte[partLen];
                Buffer.BlockCopy(data, 7, part, 0, partLen);
                asm.Parts[chunkIdx] = part;
                asm.ReceivedCount++;
                asm.TotalBytes += partLen;

                if (asm.ReceivedCount == chunkCount)
                {
                    _chunkAssemblies.Remove(msgId);
                    byte[] full = new byte[asm.TotalBytes];
                    int offset = 0;
                    for (int i = 0; i < chunkCount; i++)
                    {
                        Buffer.BlockCopy(asm.Parts[i], 0, full, offset, asm.Parts[i].Length);
                        offset += asm.Parts[i].Length;
                    }
                    if (OnPacketReceived != null) OnPacketReceived(full, full.Length);
                }
            }
        }

        private bool IsDuplicateReliable(ushort seq)
        {
            if (_recentRelSeqs.Contains(seq)) return true;
            _recentRelSeqs.Add(seq);
            _recentRelOrder.Enqueue(seq);
            while (_recentRelOrder.Count > 512)
            {
                _recentRelSeqs.Remove(_recentRelOrder.Dequeue());
            }
            return false;
        }

        public void Send(byte[] data, int length, bool reliable)
        {
            if (!IsActive || !IsConnected || _remoteEndPoint == null || length <= 0) return;

            if (!reliable)
            {
                byte[] frame = new byte[length + 1];
                frame[0] = FrameUnreliable;
                Buffer.BlockCopy(data, 0, frame, 1, length);
                SendRaw(frame);
                return;
            }

            if (length <= MaxChunkPayload)
            {
                ushort seq = NextSeq();
                byte[] frame = new byte[length + 3];
                frame[0] = FrameReliable;
                frame[1] = (byte)(seq & 0xFF);
                frame[2] = (byte)((seq >> 8) & 0xFF);
                Buffer.BlockCopy(data, 0, frame, 3, length);
                QueueReliableFrame(seq, frame);
            }
            else
            {
                int chunkCount = (length + MaxChunkPayload - 1) / MaxChunkPayload;
                if (chunkCount > 250)
                {
                    Plugin.Log.LogWarning("[UdpTransport] 可靠包过大被丢弃: " + length + " bytes");
                    return;
                }
                ushort msgId = _nextChunkMsgId++;
                if (_nextChunkMsgId == 0) _nextChunkMsgId = 1;

                for (int i = 0; i < chunkCount; i++)
                {
                    int off = i * MaxChunkPayload;
                    int len = Math.Min(MaxChunkPayload, length - off);
                    ushort seq = NextSeq();

                    byte[] frame = new byte[len + 7];
                    frame[0] = FrameReliableChunk;
                    frame[1] = (byte)(seq & 0xFF);
                    frame[2] = (byte)((seq >> 8) & 0xFF);
                    frame[3] = (byte)(msgId & 0xFF);
                    frame[4] = (byte)((msgId >> 8) & 0xFF);
                    frame[5] = (byte)i;
                    frame[6] = (byte)chunkCount;
                    Buffer.BlockCopy(data, off, frame, 7, len);
                    QueueReliableFrame(seq, frame);
                }
            }
        }

        private ushort NextSeq()
        {
            ushort seq = _nextReliableSeq++;
            if (_nextReliableSeq == 0) _nextReliableSeq = 1;
            return seq;
        }

        private void QueueReliableFrame(ushort seq, byte[] frame)
        {
            SendRaw(frame);
            _pendingReliable.Add(new PendingReliable
            {
                Seq = seq,
                Frame = frame,
                LastSendTime = Time.unscaledTime,
                Retries = 0
            });
        }

        private void SendRaw(byte[] bytes)
        {
            if (_client == null || _remoteEndPoint == null) return;
            try
            {
                _client.Send(bytes, bytes.Length, _remoteEndPoint);
            }
            catch { }
        }

        public void Disconnect(string reason = null)
        {
            if (IsConnected && _remoteEndPoint != null)
            {
                SendRaw(new byte[] { FrameBye });
            }
            DisconnectInternal(true, reason ?? "已断开 UDP 连接");
        }

        private void DisconnectInternal(bool notify, string reason)
        {
            bool wasActive = IsActive || IsConnected;
            _running = false;
            IsActive = false;
            IsConnected = false;
            _remoteEndPoint = null;
            _pendingReliable.Clear();
            _recentRelSeqs.Clear();
            _recentRelOrder.Clear();
            _chunkAssemblies.Clear();

            if (_client != null)
            {
                try { _client.Close(); } catch { }
                _client = null;
            }

            lock (_queueLock)
            {
                _incoming.Clear();
            }

            ConnectionDetail = "未连接";
            StatusText = string.IsNullOrEmpty(reason) ? "UDP 直连就绪" : reason;

            if (notify && wasActive && OnDisconnected != null)
            {
                OnDisconnected(StatusText);
            }
        }

        public void Dispose()
        {
            DisconnectInternal(false, null);
        }
    }
}
