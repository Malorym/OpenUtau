using System;
using System.Collections.Generic;

namespace OpenUtau.Core.Collaboration {
    public enum CollaborationConnectionState {
        Disabled,
        Disconnected,
        Hosting,
        Connected,
    }

    public enum CollaborationRole {
        None,
        Host,
        Guest,
    }

    public enum CollaborationLockScope {
        Part,
    }

    public sealed class CollaboratorPresence {
        public string ParticipantId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public bool IsLocal { get; init; }
        public int? TrackNo { get; init; }
        public int? PartNo { get; init; }
        public int? Tick { get; init; }
        public int? Tone { get; init; }
        public double? YNormalized { get; init; }
        public double? TrackPosition { get; init; }
        public bool IsClicking { get; init; }
        public DateTimeOffset LastSeenAt { get; init; } = DateTimeOffset.UtcNow;
    }

    public sealed class CollaborationLock {
        public CollaborationLockScope Scope { get; init; }
        public string ResourceKey { get; init; } = string.Empty;
        public string OwnerParticipantId { get; init; } = string.Empty;
        public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
        public bool IsSoftLock { get; init; } = true;
    }

    public sealed class CollaborationSessionState {
        public bool Enabled { get; init; }
        public string SessionId { get; init; } = string.Empty;
        public CollaborationConnectionState ConnectionState { get; init; }
        public CollaborationRole LocalRole { get; init; }
        public string LocalParticipantId { get; init; } = string.Empty;
        public IReadOnlyList<CollaboratorPresence> Collaborators { get; init; } = Array.Empty<CollaboratorPresence>();
        public IReadOnlyList<CollaborationLock> Locks { get; init; } = Array.Empty<CollaborationLock>();

        public int RemoteParticipantCount => Math.Max(0, Collaborators.Count - (string.IsNullOrEmpty(LocalParticipantId) ? 0 : 1));

        public string StatusText {
            get {
                if (!Enabled || ConnectionState == CollaborationConnectionState.Disabled) {
                    return "Collab: disabled";
                }
                return ConnectionState switch {
                    CollaborationConnectionState.Disconnected => "Collab: offline",
                    CollaborationConnectionState.Hosting => $"Collab: hosting ({RemoteParticipantCount} remote)",
                    CollaborationConnectionState.Connected => $"Collab: connected ({RemoteParticipantCount} remote)",
                    _ => "Collab: unknown",
                };
            }
        }
    }
}