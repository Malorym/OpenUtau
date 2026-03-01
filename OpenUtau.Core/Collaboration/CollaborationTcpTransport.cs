using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace OpenUtau.Core.Collaboration {
    internal sealed class CollaborationTcpTransport : IDisposable {
        private static readonly JsonSerializerOptions jsonOptions = new JsonSerializerOptions {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        private readonly CollaborationManager manager;
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private readonly ConcurrentDictionary<TcpClient, RemotePeer> peers = new ConcurrentDictionary<TcpClient, RemotePeer>();

        private TcpListener? listener;
        private RemotePeer? serverPeer;
        private bool disposed;
        private bool isHost;

        private CollaborationTcpTransport(CollaborationManager manager) {
            this.manager = manager;
        }

        public static async Task<CollaborationTcpTransport> StartHostAsync(CollaborationManager manager, int port) {
            var transport = new CollaborationTcpTransport(manager) {
                isHost = true,
            };
            transport.listener = new TcpListener(IPAddress.Any, port);
            transport.listener.Start();
            _ = Task.Run(() => transport.HostAcceptLoopAsync(transport.cts.Token));
            await Task.CompletedTask;
            Log.Information("Collaboration host listening on 0.0.0.0:{Port}", port);
            return transport;
        }

        public static async Task<CollaborationTcpTransport> StartGuestAsync(
            CollaborationManager manager,
            string host,
            int port) {
            var transport = new CollaborationTcpTransport(manager) {
                isHost = false,
            };
            var client = new TcpClient();
            await client.ConnectAsync(host, port);
            var peer = CreatePeer(client);
            transport.serverPeer = peer;
            _ = Task.Run(() => transport.ReadLoopAsync(peer, transport.cts.Token));

            var local = manager.State.Collaborators.FirstOrDefault(c => c.ParticipantId == manager.State.LocalParticipantId);
            if (local != null) {
                await SendAsync(peer, new WireMessage {
                    Type = "hello",
                    ParticipantId = local.ParticipantId,
                    DisplayName = local.DisplayName,
                });
            }
            return transport;
        }

        public void BroadcastCursor(CollaboratorPresence localPresence) {
            var msg = new WireMessage {
                Type = "cursor",
                ParticipantId = localPresence.ParticipantId,
                DisplayName = localPresence.DisplayName,
                TrackNo = localPresence.TrackNo,
                PartNo = localPresence.PartNo,
                Tick = localPresence.Tick,
                Tone = localPresence.Tone,
                YNormalized = localPresence.YNormalized,
                TrackPosition = localPresence.TrackPosition,
                IsClicking = localPresence.IsClicking,
            };
            if (isHost) {
                _ = BroadcastToPeersAsync(msg);
            } else if (serverPeer != null) {
                _ = SendAsync(serverPeer, msg);
            }
        }

        public void BroadcastLock(CollaborationLock lockInfo, bool acquire) {
            var msg = new WireMessage {
                Type = "lock",
                ResourceKey = lockInfo.ResourceKey,
                OwnerParticipantId = lockInfo.OwnerParticipantId,
                IsAcquire = acquire,
            };
            if (isHost) {
                _ = BroadcastToPeersAsync(msg);
            } else if (serverPeer != null) {
                _ = SendAsync(serverPeer, msg);
            }
        }

        public void BroadcastProjectSnapshot(string projectYaml) {
            if (string.IsNullOrWhiteSpace(projectYaml)) {
                return;
            }
            var encoded = EncodeSnapshot(projectYaml);
            if (string.IsNullOrWhiteSpace(encoded)) {
                return;
            }
            var local = manager.State.Collaborators.FirstOrDefault(c => c.ParticipantId == manager.State.LocalParticipantId);
            var msg = new WireMessage {
                Type = "project-snapshot",
                ParticipantId = local?.ParticipantId,
                DisplayName = local?.DisplayName,
                ProjectBase64 = encoded,
            };
            if (isHost) {
                _ = BroadcastToPeersAsync(msg);
            } else if (serverPeer != null) {
                _ = SendAsync(serverPeer, msg);
            }
        }

        private async Task HostAcceptLoopAsync(CancellationToken token) {
            if (listener == null) {
                return;
            }
            while (!token.IsCancellationRequested) {
                try {
                    var client = await listener.AcceptTcpClientAsync(token);
                    var peer = CreatePeer(client);
                    peers.TryAdd(client, peer);
                    _ = Task.Run(() => ReadLoopAsync(peer, token), token);
                } catch (OperationCanceledException) {
                    break;
                } catch (Exception e) {
                    Log.Warning(e, "Failed accepting collaboration peer.");
                }
            }
        }

        private async Task ReadLoopAsync(RemotePeer peer, CancellationToken token) {
            try {
                while (!token.IsCancellationRequested) {
                    var line = await peer.Reader.ReadLineAsync();
                    if (line == null) {
                        break;
                    }
                    WireMessage? message = null;
                    try {
                        message = JsonSerializer.Deserialize<WireMessage>(line, jsonOptions);
                    } catch (Exception e) {
                        Log.Warning(e, "Failed to parse collaboration message: {Line}", line);
                    }
                    if (message == null || string.IsNullOrWhiteSpace(message.Type)) {
                        continue;
                    }
                    await HandleMessageAsync(peer, message);
                }
            } catch (Exception e) {
                Log.Warning(e, "Collaboration read loop ended with error.");
            } finally {
                HandleDisconnect(peer);
            }
        }

        private async Task HandleMessageAsync(RemotePeer sourcePeer, WireMessage msg) {
            if (isHost) {
                await HandleHostMessageAsync(sourcePeer, msg);
            } else {
                await HandleGuestMessageAsync(msg);
            }
        }

        private async Task HandleHostMessageAsync(RemotePeer sourcePeer, WireMessage msg) {
            switch (msg.Type) {
                case "hello": {
                    sourcePeer.ParticipantId = msg.ParticipantId ?? string.Empty;
                    sourcePeer.DisplayName = string.IsNullOrWhiteSpace(msg.DisplayName) ? "Guest" : msg.DisplayName;
                    manager.ApplyRemoteParticipantJoined(sourcePeer.ParticipantId, sourcePeer.DisplayName);

                    var state = manager.State;
                    await SendAsync(sourcePeer, new WireMessage {
                        Type = "welcome",
                        SessionId = state.SessionId,
                        ParticipantId = state.LocalParticipantId,
                        Collaborators = state.Collaborators.ToList(),
                        Locks = state.Locks.ToList(),
                        ProjectBase64 = EncodeSnapshot(CollaborationManager.SerializeCurrentProject()),
                    });

                    await BroadcastToPeersAsync(new WireMessage {
                        Type = "participant-joined",
                        ParticipantId = sourcePeer.ParticipantId,
                        DisplayName = sourcePeer.DisplayName,
                    }, except: sourcePeer);
                    break;
                }
                case "cursor": {
                    if (string.IsNullOrWhiteSpace(msg.ParticipantId)) {
                        return;
                    }
                    var remote = new CollaboratorPresence {
                        ParticipantId = msg.ParticipantId,
                        DisplayName = msg.DisplayName ?? sourcePeer.DisplayName,
                        IsLocal = false,
                        TrackNo = msg.TrackNo,
                        PartNo = msg.PartNo,
                        Tick = msg.Tick,
                        Tone = msg.Tone,
                        YNormalized = msg.YNormalized,
                        TrackPosition = msg.TrackPosition,
                        IsClicking = msg.IsClicking ?? false,
                        LastSeenAt = DateTimeOffset.UtcNow,
                    };
                    manager.ApplyRemoteCursor(remote);
                    await BroadcastToPeersAsync(msg, except: sourcePeer);
                    break;
                }
                case "lock": {
                    if (string.IsNullOrWhiteSpace(msg.OwnerParticipantId) || string.IsNullOrWhiteSpace(msg.ResourceKey)) {
                        return;
                    }
                    var lockInfo = new CollaborationLock {
                        Scope = CollaborationLockScope.Part,
                        ResourceKey = msg.ResourceKey,
                        OwnerParticipantId = msg.OwnerParticipantId,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        IsSoftLock = true,
                    };
                    manager.ApplyRemoteLock(lockInfo, msg.IsAcquire ?? false);
                    await BroadcastToPeersAsync(msg, except: sourcePeer);
                    break;
                }
                case "project-snapshot": {
                    var projectYaml = DecodeSnapshot(msg.ProjectBase64);
                    if (string.IsNullOrWhiteSpace(projectYaml)) {
                        return;
                    }
                    manager.ApplyRemoteProjectSnapshot(projectYaml, sourcePeer.ParticipantId);
                    await BroadcastToPeersAsync(new WireMessage {
                        Type = "project-snapshot",
                        ParticipantId = sourcePeer.ParticipantId,
                        DisplayName = sourcePeer.DisplayName,
                        ProjectBase64 = msg.ProjectBase64,
                    }, except: sourcePeer);
                    break;
                }
            }
        }

        private async Task HandleGuestMessageAsync(WireMessage msg) {
            switch (msg.Type) {
                case "welcome": {
                    manager.ApplyWelcome(
                        msg.SessionId ?? string.Empty,
                        msg.Collaborators ?? new List<CollaboratorPresence>(),
                        msg.Locks ?? new List<CollaborationLock>());
                    var projectYaml = DecodeSnapshot(msg.ProjectBase64);
                    if (!string.IsNullOrWhiteSpace(projectYaml)) {
                        manager.ApplyRemoteProjectSnapshot(projectYaml, msg.ParticipantId);
                    }
                    break;
                }
                case "participant-joined": {
                    if (!string.IsNullOrWhiteSpace(msg.ParticipantId)) {
                        manager.ApplyRemoteParticipantJoined(msg.ParticipantId, msg.DisplayName ?? "Guest");
                    }
                    break;
                }
                case "participant-left": {
                    if (!string.IsNullOrWhiteSpace(msg.ParticipantId)) {
                        manager.ApplyRemoteParticipantLeft(msg.ParticipantId);
                    }
                    break;
                }
                case "cursor": {
                    if (string.IsNullOrWhiteSpace(msg.ParticipantId)) {
                        return;
                    }
                    var remote = new CollaboratorPresence {
                        ParticipantId = msg.ParticipantId,
                        DisplayName = msg.DisplayName ?? "Guest",
                        IsLocal = false,
                        TrackNo = msg.TrackNo,
                        PartNo = msg.PartNo,
                        Tick = msg.Tick,
                        Tone = msg.Tone,
                        YNormalized = msg.YNormalized,
                        TrackPosition = msg.TrackPosition,
                        IsClicking = msg.IsClicking ?? false,
                        LastSeenAt = DateTimeOffset.UtcNow,
                    };
                    manager.ApplyRemoteCursor(remote);
                    break;
                }
                case "lock": {
                    if (string.IsNullOrWhiteSpace(msg.OwnerParticipantId) || string.IsNullOrWhiteSpace(msg.ResourceKey)) {
                        return;
                    }
                    var lockInfo = new CollaborationLock {
                        Scope = CollaborationLockScope.Part,
                        ResourceKey = msg.ResourceKey,
                        OwnerParticipantId = msg.OwnerParticipantId,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        IsSoftLock = true,
                    };
                    manager.ApplyRemoteLock(lockInfo, msg.IsAcquire ?? false);
                    break;
                }
                case "project-snapshot": {
                    var projectYaml = DecodeSnapshot(msg.ProjectBase64);
                    if (!string.IsNullOrWhiteSpace(projectYaml)) {
                        manager.ApplyRemoteProjectSnapshot(projectYaml, msg.ParticipantId);
                    }
                    break;
                }
            }
            await Task.CompletedTask;
        }

        private async Task BroadcastToPeersAsync(WireMessage message, RemotePeer? except = null) {
            foreach (var peer in peers.Values.ToList()) {
                if (except != null && peer.Client == except.Client) {
                    continue;
                }
                await SendAsync(peer, message);
            }
        }

        private static string? EncodeSnapshot(string snapshot) {
            if (string.IsNullOrWhiteSpace(snapshot)) {
                return null;
            }
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(snapshot));
        }

        private static string? DecodeSnapshot(string? snapshotBase64) {
            if (string.IsNullOrWhiteSpace(snapshotBase64)) {
                return null;
            }
            try {
                return Encoding.UTF8.GetString(Convert.FromBase64String(snapshotBase64));
            } catch (Exception e) {
                Log.Warning(e, "Failed to decode collaboration snapshot payload.");
                return null;
            }
        }

        private static async Task SendAsync(RemotePeer peer, WireMessage message) {
            try {
                var json = JsonSerializer.Serialize(message, jsonOptions);
                await peer.Writer.WriteLineAsync(json);
                await peer.Writer.FlushAsync();
            } catch (Exception e) {
                Log.Warning(e, "Failed sending collaboration message {Type}", message.Type);
            }
        }

        private void HandleDisconnect(RemotePeer peer) {
            try {
                peer.Client.Close();
            } catch {
            }
            peers.TryRemove(peer.Client, out _);
            if (isHost && !string.IsNullOrWhiteSpace(peer.ParticipantId)) {
                manager.ApplyRemoteParticipantLeft(peer.ParticipantId);
                _ = BroadcastToPeersAsync(new WireMessage {
                    Type = "participant-left",
                    ParticipantId = peer.ParticipantId,
                    DisplayName = peer.DisplayName,
                });
            } else if (!isHost && !disposed && serverPeer != null && peer.Client == serverPeer.Client) {
                manager.LeaveSession();
            }
        }

        private static RemotePeer CreatePeer(TcpClient client) {
            var stream = client.GetStream();
            return new RemotePeer {
                Client = client,
                Reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true),
                Writer = new StreamWriter(stream, Encoding.UTF8, bufferSize: 1024, leaveOpen: true),
            };
        }

        public void Dispose() {
            if (disposed) {
                return;
            }
            disposed = true;
            try {
                cts.Cancel();
            } catch {
            }
            try {
                listener?.Stop();
            } catch {
            }
            foreach (var peer in peers.Values) {
                try {
                    peer.Client.Close();
                } catch {
                }
            }
            if (serverPeer != null) {
                try {
                    serverPeer.Client.Close();
                } catch {
                }
            }
            cts.Dispose();
        }

        private sealed class RemotePeer {
            public required TcpClient Client { get; init; }
            public required StreamReader Reader { get; init; }
            public required StreamWriter Writer { get; init; }
            public string ParticipantId { get; set; } = string.Empty;
            public string DisplayName { get; set; } = string.Empty;
        }

        private sealed class WireMessage {
            public string Type { get; set; } = string.Empty;
            public string? SessionId { get; set; }
            public string? ParticipantId { get; set; }
            public string? DisplayName { get; set; }
            public int? TrackNo { get; set; }
            public int? PartNo { get; set; }
            public int? Tick { get; set; }
            public int? Tone { get; set; }
            public double? YNormalized { get; set; }
            public double? TrackPosition { get; set; }
            public bool? IsClicking { get; set; }
            public string? ResourceKey { get; set; }
            public string? OwnerParticipantId { get; set; }
            public bool? IsAcquire { get; set; }
            public List<CollaboratorPresence>? Collaborators { get; set; }
            public List<CollaborationLock>? Locks { get; set; }
            public string? ProjectBase64 { get; set; }
        }
    }
}