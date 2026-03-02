using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenUtau.Core.Util;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Collaboration {
    public class CollaborationManager : SingletonBase<CollaborationManager>, ICmdSubscriber {
        private readonly object stateLock = new object();
        private CollaborationTcpTransport? transport;
        private bool subscribedToDocManager;
        private int snapshotDebounceToken;
        private volatile bool suppressOutgoingProjectSync;
        private DateTimeOffset suppressOutgoingUntil;
        private string lastAppliedSnapshotHash = string.Empty;
        private string lastSentSnapshotHash = string.Empty;
        private CollaborationSessionState state = new CollaborationSessionState {
            Enabled = false,
            ConnectionState = CollaborationConnectionState.Disabled,
            LocalRole = CollaborationRole.None,
        };

        CollaborationManager() { }

        public event Action<CollaborationSessionState>? StateChanged;

        public CollaborationSessionState State {
            get {
                lock (stateLock) {
                    return state;
                }
            }
        }

        public void Initialize(bool enabled = true) {
            if (!subscribedToDocManager) {
                DocManager.Inst.AddSubscriber(this);
                subscribedToDocManager = true;
            }
            if (!enabled) {
                UpdateState(new CollaborationSessionState {
                    Enabled = false,
                    ConnectionState = CollaborationConnectionState.Disabled,
                    LocalRole = CollaborationRole.None,
                });
                Log.Information("Collaboration is disabled.");
                return;
            }
            UpdateState(new CollaborationSessionState {
                Enabled = true,
                ConnectionState = CollaborationConnectionState.Disconnected,
                LocalRole = CollaborationRole.None,
            });
            Log.Information("Collaboration manager initialized.");
        }

        public void StartHost(string displayName) {
            transport?.Dispose();
            transport = null;
            var participantId = Guid.NewGuid().ToString("N");
            var sessionId = Guid.NewGuid().ToString("N")[..8];
            var collaborator = new CollaboratorPresence {
                ParticipantId = participantId,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Host" : displayName,
                IsLocal = true,
                LastSeenAt = DateTimeOffset.UtcNow,
            };
            UpdateState(new CollaborationSessionState {
                Enabled = true,
                SessionId = sessionId,
                ConnectionState = CollaborationConnectionState.Hosting,
                LocalRole = CollaborationRole.Host,
                LocalParticipantId = participantId,
                Collaborators = new[] { collaborator },
                Locks = Array.Empty<CollaborationLock>(),
            });
            Log.Information("Collaboration hosting started. Session={SessionId}", sessionId);
        }

        public void JoinAsGuest(string sessionId, string displayName) {
            transport?.Dispose();
            transport = null;
            var participantId = Guid.NewGuid().ToString("N");
            var collaborator = new CollaboratorPresence {
                ParticipantId = participantId,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Guest" : displayName,
                IsLocal = true,
                LastSeenAt = DateTimeOffset.UtcNow,
            };
            UpdateState(new CollaborationSessionState {
                Enabled = true,
                SessionId = sessionId,
                ConnectionState = CollaborationConnectionState.Connected,
                LocalRole = CollaborationRole.Guest,
                LocalParticipantId = participantId,
                Collaborators = new[] { collaborator },
                Locks = Array.Empty<CollaborationLock>(),
            });
            Log.Information("Collaboration guest joined. Session={SessionId}", sessionId);
        }

        public async Task<bool> StartLocalSessionAsync(string displayName, int port = 28080) {
            StartHost(displayName);
            try {
                transport = await CollaborationTcpTransport.StartHostAsync(this, port);
                return true;
            } catch (Exception e) {
                Log.Error(e, "Failed to start collaboration host transport.");
                LeaveSession();
                return false;
            }
        }

        public async Task<bool> JoinLocalSessionAsync(string host, int port, string displayName) {
            JoinAsGuest("", displayName);
            try {
                transport = await CollaborationTcpTransport.StartGuestAsync(this, host, port);
                return true;
            } catch (Exception e) {
                Log.Error(e, "Failed to connect collaboration guest transport.");
                LeaveSession();
                return false;
            }
        }

        public void LeaveSession() {
            transport?.Dispose();
            transport = null;
            var previous = State;
            UpdateState(new CollaborationSessionState {
                Enabled = previous.Enabled,
                ConnectionState = previous.Enabled
                    ? CollaborationConnectionState.Disconnected
                    : CollaborationConnectionState.Disabled,
                LocalRole = CollaborationRole.None,
            });
            Log.Information("Collaboration session left.");
        }

        public void UpsertRemoteCollaborators(IReadOnlyList<CollaboratorPresence> remoteCollaborators) {
            var previous = State;
            var local = previous.Collaborators.FirstOrDefault(c => c.ParticipantId == previous.LocalParticipantId && c.IsLocal);
            var collaborators = new List<CollaboratorPresence>();
            if (local != null) {
                collaborators.Add(local);
            }
            collaborators.AddRange(remoteCollaborators.Where(c => !c.IsLocal));
            UpdateState(new CollaborationSessionState {
                Enabled = previous.Enabled,
                SessionId = previous.SessionId,
                ConnectionState = previous.ConnectionState,
                LocalRole = previous.LocalRole,
                LocalParticipantId = previous.LocalParticipantId,
                Collaborators = collaborators,
                Locks = previous.Locks,
            });
        }

        public void UpdateLocalCursor(int? trackNo, int? partNo, int? tick, int? tone,
            double? yNormalized = null, double? trackPosition = null, bool? isClicking = null) {
            var previous = State;
            if (string.IsNullOrEmpty(previous.LocalParticipantId)) {
                return;
            }
            var currentLocal = previous.Collaborators.FirstOrDefault(c => c.ParticipantId == previous.LocalParticipantId);
            var nextTrackNo = trackNo ?? currentLocal?.TrackNo;
            var nextPartNo = partNo ?? currentLocal?.PartNo;
            var nextTone = tone ?? currentLocal?.Tone;
            var nextYNormalized = yNormalized ?? currentLocal?.YNormalized;
            var nextTrackPosition = trackPosition ?? currentLocal?.TrackPosition;
            var nextIsClicking = isClicking ?? currentLocal?.IsClicking ?? false;
            if (currentLocal != null &&
                currentLocal.TrackNo == nextTrackNo &&
                currentLocal.PartNo == nextPartNo &&
                currentLocal.Tick == tick &&
                currentLocal.Tone == nextTone &&
                currentLocal.YNormalized == nextYNormalized &&
                currentLocal.TrackPosition == nextTrackPosition &&
                currentLocal.IsClicking == nextIsClicking) {
                return;
            }
            var collaborators = previous.Collaborators
                .Select(c => c.ParticipantId == previous.LocalParticipantId
                    ? new CollaboratorPresence {
                        ParticipantId = c.ParticipantId,
                        DisplayName = c.DisplayName,
                        IsLocal = true,
                        TrackNo = nextTrackNo,
                        PartNo = nextPartNo,
                        Tick = tick,
                        Tone = nextTone,
                        YNormalized = nextYNormalized,
                        TrackPosition = nextTrackPosition,
                        IsClicking = nextIsClicking,
                        LastSeenAt = DateTimeOffset.UtcNow,
                    }
                    : c)
                .ToArray();
            UpdateState(new CollaborationSessionState {
                Enabled = previous.Enabled,
                SessionId = previous.SessionId,
                ConnectionState = previous.ConnectionState,
                LocalRole = previous.LocalRole,
                LocalParticipantId = previous.LocalParticipantId,
                Collaborators = collaborators,
                Locks = previous.Locks,
            });
            var local = collaborators.FirstOrDefault(c => c.ParticipantId == previous.LocalParticipantId);
            if (local != null) {
                // TODO(collab): Cursor updates are currently sent on every state change, need to maybe optimize with rate-limiting/coalescing (e.g. 20-30Hz, send latest only)?
                transport?.BroadcastCursor(local);
            }
        }

        public bool TryAcquirePartLock(string partKey, out string? ownerParticipantId) {
            var previous = State;
            ownerParticipantId = null;
            if (string.IsNullOrWhiteSpace(partKey) || string.IsNullOrEmpty(previous.LocalParticipantId)) {
                return false;
            }
            var lockEntry = previous.Locks.FirstOrDefault(l => l.Scope == CollaborationLockScope.Part && l.ResourceKey == partKey);
            if (lockEntry != null && lockEntry.OwnerParticipantId != previous.LocalParticipantId) {
                ownerParticipantId = lockEntry.OwnerParticipantId;
                return false;
            }
            var newLocks = previous.Locks
                .Where(l => !(l.Scope == CollaborationLockScope.Part && l.ResourceKey == partKey))
                .Append(new CollaborationLock {
                    Scope = CollaborationLockScope.Part,
                    ResourceKey = partKey,
                    OwnerParticipantId = previous.LocalParticipantId,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    IsSoftLock = true,
                })
                .ToArray();
            UpdateState(new CollaborationSessionState {
                Enabled = previous.Enabled,
                SessionId = previous.SessionId,
                ConnectionState = previous.ConnectionState,
                LocalRole = previous.LocalRole,
                LocalParticipantId = previous.LocalParticipantId,
                Collaborators = previous.Collaborators,
                Locks = newLocks,
            });
            transport?.BroadcastLock(new CollaborationLock {
                Scope = CollaborationLockScope.Part,
                ResourceKey = partKey,
                OwnerParticipantId = previous.LocalParticipantId,
                UpdatedAt = DateTimeOffset.UtcNow,
                IsSoftLock = true,
            }, acquire: true);
            return true;
        }

        public bool ReleasePartLock(string partKey) {
            var previous = State;
            if (string.IsNullOrWhiteSpace(partKey) || string.IsNullOrEmpty(previous.LocalParticipantId)) {
                return false;
            }
            var newLocks = previous.Locks
                .Where(l => !(l.Scope == CollaborationLockScope.Part &&
                    l.ResourceKey == partKey &&
                    l.OwnerParticipantId == previous.LocalParticipantId))
                .ToArray();
            if (newLocks.Length == previous.Locks.Count) {
                return false;
            }
            UpdateState(new CollaborationSessionState {
                Enabled = previous.Enabled,
                SessionId = previous.SessionId,
                ConnectionState = previous.ConnectionState,
                LocalRole = previous.LocalRole,
                LocalParticipantId = previous.LocalParticipantId,
                Collaborators = previous.Collaborators,
                Locks = newLocks,
            });
            transport?.BroadcastLock(new CollaborationLock {
                Scope = CollaborationLockScope.Part,
                ResourceKey = partKey,
                OwnerParticipantId = previous.LocalParticipantId,
                UpdatedAt = DateTimeOffset.UtcNow,
                IsSoftLock = true,
            }, acquire: false);
            return true;
        }

        internal void ApplyWelcome(string sessionId, IReadOnlyList<CollaboratorPresence> collaborators, IReadOnlyList<CollaborationLock> locks) {
            var previous = State;
            var mergedCollaborators = collaborators
                .Where(c => c.ParticipantId != previous.LocalParticipantId)
                .ToList();
            var local = previous.Collaborators.FirstOrDefault(c => c.ParticipantId == previous.LocalParticipantId);
            if (local != null) {
                mergedCollaborators.Insert(0, local);
            }
            UpdateState(new CollaborationSessionState {
                Enabled = previous.Enabled,
                SessionId = string.IsNullOrWhiteSpace(sessionId) ? previous.SessionId : sessionId,
                ConnectionState = CollaborationConnectionState.Connected,
                LocalRole = previous.LocalRole,
                LocalParticipantId = previous.LocalParticipantId,
                Collaborators = mergedCollaborators,
                Locks = locks,
            });
        }

        internal void ApplyRemoteProjectSnapshot(string projectYaml, string? sourceParticipantId) {
            if (string.IsNullOrWhiteSpace(projectYaml)) {
                return;
            }
            if (DocManager.Inst.HasOpenUndoGroup) {
                return;
            }
            var snapshotHash = HashSnapshot(projectYaml);
            if (snapshotHash == lastAppliedSnapshotHash) {
                return;
            }
            try {
                lastAppliedSnapshotHash = snapshotHash;
                lastSentSnapshotHash = snapshotHash;
                suppressOutgoingProjectSync = true;
                var localProject = DocManager.Inst.Project;
                var project = Yaml.DefaultDeserializer.Deserialize<UProject>(projectYaml);
                PreserveLocalTrackSingerAssignments(project, localProject);
                OpenUtau.Core.Format.Ustx.AddDefaultExpressions(project);
                project.Saved = false;
                project.AfterLoad();
                project.ValidateFull();
                DocManager.Inst.ExecuteCmd(new LoadProjectNotification(project));
            } catch (Exception e) {
                Log.Warning(e, "Failed to apply remote collaboration snapshot.");
            } finally {
                suppressOutgoingUntil = DateTimeOffset.UtcNow.AddMilliseconds(900);
                suppressOutgoingProjectSync = false;
            }
        }

        internal void ApplyRemoteParticipantJoined(string participantId, string displayName) {
            var previous = State;
            if (string.IsNullOrWhiteSpace(participantId) || participantId == previous.LocalParticipantId) {
                return;
            }
            if (previous.Collaborators.Any(c => c.ParticipantId == participantId)) {
                return;
            }
            var collaborators = previous.Collaborators
                .Append(new CollaboratorPresence {
                    ParticipantId = participantId,
                    DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Guest" : displayName,
                    IsLocal = false,
                    LastSeenAt = DateTimeOffset.UtcNow,
                })
                .ToArray();
            UpdateState(new CollaborationSessionState {
                Enabled = previous.Enabled,
                SessionId = previous.SessionId,
                ConnectionState = previous.ConnectionState,
                LocalRole = previous.LocalRole,
                LocalParticipantId = previous.LocalParticipantId,
                Collaborators = collaborators,
                Locks = previous.Locks,
            });
        }

        internal void ApplyRemoteParticipantLeft(string participantId) {
            var previous = State;
            if (string.IsNullOrWhiteSpace(participantId) || participantId == previous.LocalParticipantId) {
                return;
            }
            var collaborators = previous.Collaborators.Where(c => c.ParticipantId != participantId).ToArray();
            var locks = previous.Locks.Where(l => l.OwnerParticipantId != participantId).ToArray();
            UpdateState(new CollaborationSessionState {
                Enabled = previous.Enabled,
                SessionId = previous.SessionId,
                ConnectionState = previous.ConnectionState,
                LocalRole = previous.LocalRole,
                LocalParticipantId = previous.LocalParticipantId,
                Collaborators = collaborators,
                Locks = locks,
            });
        }

        internal void ApplyRemoteCursor(CollaboratorPresence remotePresence) {
            var previous = State;
            if (remotePresence.ParticipantId == previous.LocalParticipantId) {
                return;
            }
            bool found = false;
            var collaborators = previous.Collaborators
                .Select(c => {
                    if (c.ParticipantId != remotePresence.ParticipantId) {
                        return c;
                    }
                    found = true;
                    return new CollaboratorPresence {
                        ParticipantId = c.ParticipantId,
                        DisplayName = string.IsNullOrWhiteSpace(remotePresence.DisplayName) ? c.DisplayName : remotePresence.DisplayName,
                        IsLocal = false,
                        TrackNo = remotePresence.TrackNo,
                        PartNo = remotePresence.PartNo,
                        Tick = remotePresence.Tick,
                        Tone = remotePresence.Tone,
                        YNormalized = remotePresence.YNormalized,
                        TrackPosition = remotePresence.TrackPosition,
                        IsClicking = remotePresence.IsClicking,
                        LastSeenAt = DateTimeOffset.UtcNow,
                    };
                })
                .ToList();
            if (!found) {
                collaborators.Add(new CollaboratorPresence {
                    ParticipantId = remotePresence.ParticipantId,
                    DisplayName = string.IsNullOrWhiteSpace(remotePresence.DisplayName) ? "Guest" : remotePresence.DisplayName,
                    IsLocal = false,
                    TrackNo = remotePresence.TrackNo,
                    PartNo = remotePresence.PartNo,
                    Tick = remotePresence.Tick,
                    Tone = remotePresence.Tone,
                    YNormalized = remotePresence.YNormalized,
                    TrackPosition = remotePresence.TrackPosition,
                    IsClicking = remotePresence.IsClicking,
                    LastSeenAt = DateTimeOffset.UtcNow,
                });
            }
            UpdateState(new CollaborationSessionState {
                Enabled = previous.Enabled,
                SessionId = previous.SessionId,
                ConnectionState = previous.ConnectionState,
                LocalRole = previous.LocalRole,
                LocalParticipantId = previous.LocalParticipantId,
                Collaborators = collaborators,
                Locks = previous.Locks,
            });
        }

        internal void ApplyRemoteLock(CollaborationLock lockInfo, bool acquire) {
            var previous = State;
            if (lockInfo.OwnerParticipantId == previous.LocalParticipantId) {
                return;
            }
            IReadOnlyList<CollaborationLock> locks = acquire
                ? previous.Locks
                    .Where(l => !(l.Scope == lockInfo.Scope && l.ResourceKey == lockInfo.ResourceKey))
                    .Append(new CollaborationLock {
                        Scope = lockInfo.Scope,
                        ResourceKey = lockInfo.ResourceKey,
                        OwnerParticipantId = lockInfo.OwnerParticipantId,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        IsSoftLock = true,
                    })
                    .ToArray()
                : previous.Locks
                    .Where(l => !(l.Scope == lockInfo.Scope && l.ResourceKey == lockInfo.ResourceKey && l.OwnerParticipantId == lockInfo.OwnerParticipantId))
                    .ToArray();
            UpdateState(new CollaborationSessionState {
                Enabled = previous.Enabled,
                SessionId = previous.SessionId,
                ConnectionState = previous.ConnectionState,
                LocalRole = previous.LocalRole,
                LocalParticipantId = previous.LocalParticipantId,
                Collaborators = previous.Collaborators,
                Locks = locks,
            });
        }

        public static string ToPartKey(UPart part) {
            return $"{part.trackNo}:{part.position}:{part.Duration}:{part.GetType().Name}:{part.name}";
        }

        public void OnNext(UCommand cmd, bool isUndo) {
            if (suppressOutgoingProjectSync || DateTimeOffset.UtcNow < suppressOutgoingUntil) {
                return;
            }
            var current = State;
            if (!current.Enabled ||
                current.ConnectionState == CollaborationConnectionState.Disabled ||
                current.ConnectionState == CollaborationConnectionState.Disconnected ||
                transport == null) {
                return;
            }
            if (cmd is PreRenderNotification || cmd is LoadProjectNotification) {
                // TODO(collab): Replace full-project snapshot sync in future
                QueueProjectSnapshotBroadcast();
            }
        }

        private void QueueProjectSnapshotBroadcast() {
            var myToken = Interlocked.Increment(ref snapshotDebounceToken);
            _ = Task.Run(async () => {
                await Task.Delay(220);
                if (myToken != Volatile.Read(ref snapshotDebounceToken)) {
                    return;
                }
                var snapshot = SerializeCurrentProject();
                if (string.IsNullOrWhiteSpace(snapshot)) {
                    return;
                }
                var snapshotHash = HashSnapshot(snapshot);
                if (snapshotHash == lastSentSnapshotHash) {
                    return;
                }
                lastSentSnapshotHash = snapshotHash;
                transport?.BroadcastProjectSnapshot(snapshot);
            });
        }

        internal static string SerializeCurrentProject() {
            try {
                var project = DocManager.Inst.Project;
                if (project == null) {
                    return string.Empty;
                }
                lock (project) {
                    project.BeforeSave();
                    var text = Yaml.DefaultSerializer.Serialize(project);
                    project.AfterSave();
                    return text;
                }
            } catch (Exception e) {
                Log.Warning(e, "Failed to serialize collaboration project snapshot.");
                return string.Empty;
            }
        }

        private static string HashSnapshot(string snapshot) {
            if (string.IsNullOrEmpty(snapshot)) {
                return string.Empty;
            }
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(snapshot));
            return Convert.ToHexString(bytes);
        }

        private static void PreserveLocalTrackSingerAssignments(UProject incomingProject, UProject? localProject) {
            if (incomingProject?.tracks == null || localProject?.tracks == null) {
                return;
            }
            var count = Math.Min(incomingProject.tracks.Count, localProject.tracks.Count);
            for (int index = 0; index < count; index++) {
                var incomingTrack = incomingProject.tracks[index];
                var localTrack = localProject.tracks[index];
                if (incomingTrack == null || localTrack == null) {
                    continue;
                }
                incomingTrack.singer = localTrack.singer;
                incomingTrack.Singer = localTrack.Singer;
                incomingTrack.phonemizer = localTrack.phonemizer;
                incomingTrack.Phonemizer = localTrack.Phonemizer;
                if (incomingTrack.RendererSettings == null) {
                    incomingTrack.RendererSettings = new URenderSettings();
                }
                if (localTrack.RendererSettings != null) {
                    incomingTrack.RendererSettings.renderer = localTrack.RendererSettings.renderer;
                    incomingTrack.RendererSettings.resampler = localTrack.RendererSettings.resampler;
                    incomingTrack.RendererSettings.wavtool = localTrack.RendererSettings.wavtool;
                    incomingTrack.RendererSettings.Renderer = localTrack.RendererSettings.Renderer;
                    incomingTrack.RendererSettings.Resampler = localTrack.RendererSettings.Resampler;
                    incomingTrack.RendererSettings.Wavtool = localTrack.RendererSettings.Wavtool;
                }
            }
        }

        private void UpdateState(CollaborationSessionState newState) {
            lock (stateLock) {
                state = newState;
            }
            StateChanged?.Invoke(newState);
        }
    }
}