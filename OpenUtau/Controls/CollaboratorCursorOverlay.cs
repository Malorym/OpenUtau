using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.App.ViewModels;
using OpenUtau.Core.Collaboration;
using OpenUtau.Core.Ustx;
using OpenUtau.Core.Util;
using ReactiveUI;

namespace OpenUtau.App.Controls {
    class CollaboratorCursorOverlay : Control {
        public static readonly DirectProperty<CollaboratorCursorOverlay, double> TickWidthProperty =
            AvaloniaProperty.RegisterDirect<CollaboratorCursorOverlay, double>(
                nameof(TickWidth),
                o => o.TickWidth,
                (o, v) => o.TickWidth = v);
        public static readonly DirectProperty<CollaboratorCursorOverlay, double> TrackHeightProperty =
            AvaloniaProperty.RegisterDirect<CollaboratorCursorOverlay, double>(
                nameof(TrackHeight),
                o => o.TrackHeight,
                (o, v) => o.TrackHeight = v);
        public static readonly DirectProperty<CollaboratorCursorOverlay, double> TickOffsetProperty =
            AvaloniaProperty.RegisterDirect<CollaboratorCursorOverlay, double>(
                nameof(TickOffset),
                o => o.TickOffset,
                (o, v) => o.TickOffset = v);
        public static readonly DirectProperty<CollaboratorCursorOverlay, double> TickBaseProperty =
            AvaloniaProperty.RegisterDirect<CollaboratorCursorOverlay, double>(
                nameof(TickBase),
                o => o.TickBase,
                (o, v) => o.TickBase = v);
        public static readonly DirectProperty<CollaboratorCursorOverlay, double> TrackOffsetProperty =
            AvaloniaProperty.RegisterDirect<CollaboratorCursorOverlay, double>(
                nameof(TrackOffset),
                o => o.TrackOffset,
                (o, v) => o.TrackOffset = v);
        public static readonly DirectProperty<CollaboratorCursorOverlay, bool> UseToneForYProperty =
            AvaloniaProperty.RegisterDirect<CollaboratorCursorOverlay, bool>(
                nameof(UseToneForY),
                o => o.UseToneForY,
                (o, v) => o.UseToneForY = v);
        public static readonly DirectProperty<CollaboratorCursorOverlay, bool> UsePartTickBaseProperty =
            AvaloniaProperty.RegisterDirect<CollaboratorCursorOverlay, bool>(
                nameof(UsePartTickBase),
                o => o.UsePartTickBase,
                (o, v) => o.UsePartTickBase = v);

        public double TickWidth {
            get => tickWidth;
            private set => SetAndRaise(TickWidthProperty, ref tickWidth, value);
        }
        public double TrackHeight {
            get => trackHeight;
            private set => SetAndRaise(TrackHeightProperty, ref trackHeight, value);
        }
        public double TickOffset {
            get => tickOffset;
            private set => SetAndRaise(TickOffsetProperty, ref tickOffset, value);
        }
        public double TickBase {
            get => tickBase;
            private set => SetAndRaise(TickBaseProperty, ref tickBase, value);
        }
        public double TrackOffset {
            get => trackOffset;
            private set => SetAndRaise(TrackOffsetProperty, ref trackOffset, value);
        }
        public bool UseToneForY {
            get => useToneForY;
            set => SetAndRaise(UseToneForYProperty, ref useToneForY, value);
        }
        public bool UsePartTickBase {
            get => usePartTickBase;
            set => SetAndRaise(UsePartTickBaseProperty, ref usePartTickBase, value);
        }

        private double tickWidth;
        private double trackHeight;
        private double tickOffset;
        private double tickBase;
        private double trackOffset;
        private bool useToneForY;
        private bool usePartTickBase;

        public CollaboratorCursorOverlay() {
            IsHitTestVisible = false;
            MessageBus.Current.Listen<TracksRefreshEvent>()
                .Subscribe(_ => InvalidateVisual());
            MessageBus.Current.Listen<ThemeChangedEvent>()
                .Subscribe(_ => InvalidateVisual());
            CollaborationManager.Inst.StateChanged += _ => Dispatcher.UIThread.Post(InvalidateVisual);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
            base.OnPropertyChanged(change);
            if (change.Property == TickWidthProperty ||
                change.Property == TrackHeightProperty ||
                change.Property == TickOffsetProperty ||
                change.Property == TickBaseProperty ||
                change.Property == TrackOffsetProperty ||
                change.Property == UseToneForYProperty ||
                change.Property == UsePartTickBaseProperty) {
                InvalidateVisual();
            }
        }

        public override void Render(DrawingContext context) {
            base.Render(context);
            var state = CollaborationManager.Inst.State;
            if (!state.Enabled || state.Collaborators.Count == 0 || TickWidth <= 0 || TrackHeight <= 0) {
                return;
            }
            foreach (var collaborator in state.Collaborators) {
                if (collaborator.IsLocal || !collaborator.Tick.HasValue) {
                    continue;
                }
                var tickBase = UsePartTickBase ? GetTickBase(collaborator) : TickBase;
                var x = (collaborator.Tick.Value - tickBase - TickOffset) * TickWidth;
                var y = GetYPosition(collaborator);
                var markerBrush = collaborator.IsClicking
                    ? ThemeManager.GetTrackColor("Orange").AccentColor
                    : ThemeManager.NeutralAccentBrush;
                var name = string.IsNullOrWhiteSpace(collaborator.DisplayName)
                    ? collaborator.ParticipantId[..Math.Min(4, collaborator.ParticipantId.Length)]
                    : collaborator.DisplayName;
                var label = TextLayoutCache.Get(name, markerBrush, 11);
                bool offLeft = x < 0;
                bool offRight = x > Bounds.Width;
                bool offTop = y < 0;
                bool offBottom = y > Bounds.Height;
                if (offLeft || offRight || offTop || offBottom) {
                    DrawEdgeIndicator(context, markerBrush, name, x, y, offLeft, offRight, offTop, offBottom);
                    continue;
                }

                context.DrawEllipse(markerBrush, null, new Point(x, y), 4, 4);
                using (context.PushTransform(Matrix.CreateTranslation(x + 6, y + 6))) {
                    label.Draw(context, new Point());
                }
            }
        }

        private double GetTickBase(CollaboratorPresence collaborator) {
            if (collaborator.PartNo.HasValue) {
                var parts = DocManager.Inst.Project?.parts;
                if (parts != null && collaborator.PartNo.Value >= 0 && collaborator.PartNo.Value < parts.Count) {
                    if (parts[collaborator.PartNo.Value] is UVoicePart voicePart) {
                        return voicePart.position;
                    }
                }
            }
            return TickBase;
        }

        private void DrawEdgeIndicator(DrawingContext context, IBrush brush, string name,
            double x, double y, bool offLeft, bool offRight, bool offTop, bool offBottom) {
            var clampedX = Math.Clamp(x, 8, Math.Max(8, Bounds.Width - 8));
            var clampedY = Math.Clamp(y, 8, Math.Max(8, Bounds.Height - 8));
            var label = TextLayoutCache.Get(name, brush, 11);

            var geometry = new StreamGeometry();
            using (var geo = geometry.Open()) {
                if (offLeft || offRight) {
                    var edgeX = offLeft ? 2.0 : Bounds.Width - 2.0;
                    var bodyX = offLeft ? edgeX + 10.0 : edgeX - 10.0;
                    geo.BeginFigure(new Point(edgeX, clampedY), true);
                    geo.LineTo(new Point(bodyX, clampedY - 6));
                    geo.LineTo(new Point(bodyX, clampedY + 6));
                } else if (offTop || offBottom) {
                    var edgeY = offTop ? 2.0 : Bounds.Height - 2.0;
                    var bodyY = offTop ? edgeY + 10.0 : edgeY - 10.0;
                    geo.BeginFigure(new Point(clampedX, edgeY), true);
                    geo.LineTo(new Point(clampedX - 6, bodyY));
                    geo.LineTo(new Point(clampedX + 6, bodyY));
                } else {
                    return;
                }
                geo.EndFigure(true);
            }
            context.DrawGeometry(brush, null, geometry);

            var labelX = offLeft
                ? 16
                : offRight
                    ? Math.Max(2, Bounds.Width - 52)
                    : Math.Clamp(clampedX - 20, 2, Math.Max(2, Bounds.Width - 52));
            var labelY = offTop
                ? 12
                : offBottom
                    ? Math.Max(2, Bounds.Height - 30)
                    : Math.Clamp(clampedY + 6, 2, Math.Max(2, Bounds.Height - 14));
            using (context.PushTransform(Matrix.CreateTranslation(labelX, labelY))) {
                label.Draw(context, new Point());
            }
        }

        private double GetYPosition(CollaboratorPresence collaborator) {
            if (collaborator.TrackPosition.HasValue) {
                return (collaborator.TrackPosition.Value - TrackOffset) * TrackHeight;
            }
            if (collaborator.YNormalized.HasValue) {
                return collaborator.YNormalized.Value * Bounds.Height;
            }
            if (UseToneForY && collaborator.Tone.HasValue) {
                var trackNo = ViewConstants.MaxTone - 1 - collaborator.Tone.Value;
                return (trackNo - TrackOffset) * TrackHeight + TrackHeight * 0.5;
            }
            if (collaborator.TrackNo.HasValue) {
                return (collaborator.TrackNo.Value - TrackOffset) * TrackHeight + TrackHeight * 0.5;
            }
            return 8;
        }
    }
}
