using System;
using System.Collections.Generic;

namespace DesktopPet
{
    internal enum PetState { Walking, Climbing, Falling, Idle }
    internal enum ClimbAxis { Up, Down }

    /// Idle-only vignette layered on top of PetState.Idle: which little
    /// routine the pet is doing while it's paused, if any.
    internal enum PetActivity { None, Squat, DumbbellCurl, Wave, JumpingJack, Stretch, Eat, ThrowMoney }

    /// Which snack PetActivity.Eat is currently eating, chosen once when
    /// that activity starts so it stays the same food for the whole bite.
    internal enum FoodKind { Watermelon, Pizza }

    /// Drives where the pet is and what it's doing. Treats the taskbar-top
    /// (the primary monitor's work area) as the floor and other applications'
    /// windows as platforms/walls: it walks along the floor or a window's
    /// top edge, climbs window side edges when one blocks its path, and
    /// falls if the surface it was standing on moves or closes.
    internal sealed class PetBrain
    {
        private const double WalkSpeed = 55;        // px/sec
        private const double ClimbSpeed = 46;        // px/sec
        private const double FallSpeed = 170;        // px/sec
        private const double GaitCycleSpeed = 5.2;    // radians/sec at full walk speed
        private const double PetHeight = PetRenderer.GroundY;
        private const double LookAhead = 16;

        /// A candidate wall whose edge lands within this many pixels of the
        /// work area's own left/right boundary is treated as the screen
        /// edge itself, not a climbable window side -- never climbed.
        private const double ScreenEdgeMargin = 6;

        private readonly Random _rng = new();

        public double X { get; private set; }
        public double Y { get; private set; } // surface/contact Y the pet is at
        public PetState State { get; private set; } = PetState.Falling;
        public bool FacingRight { get; private set; } = true;
        public double GaitPhase { get; private set; }
        public double GaitStrength { get; private set; } = 1;
        public double TiltDegrees { get; private set; }
        public PetActivity Activity { get; private set; } = PetActivity.None;
        public double ActivityPhase { get; private set; }
        public FoodKind Food { get; private set; } = FoodKind.Watermelon;

        private int _direction = 1;      // +1 right/up, -1 left/down
        private double _platformLeft, _platformRight, _platformY;
        private double _wallX;
        private ClimbAxis _climbAxis;
        private double _idleTimer;
        private double _decisionCooldown;

        public void Initialize(WRect workArea)
        {
            X = (workArea.Left + workArea.Right) / 2;
            Y = workArea.Bottom;
            _platformLeft = workArea.Left;
            _platformRight = workArea.Right;
            _platformY = workArea.Bottom;
            State = PetState.Walking;
        }

        public void Update(double dt, WRect workArea, IReadOnlyList<WRect> obstaclesRaw)
        {
            var obstacles = ClipToWorkArea(obstaclesRaw, workArea);
            _decisionCooldown = Math.Max(0, _decisionCooldown - dt);

            switch (State)
            {
                case PetState.Walking: UpdateWalking(dt, workArea, obstacles); break;
                case PetState.Climbing: UpdateClimbing(dt, workArea, obstacles); break;
                case PetState.Falling: UpdateFalling(dt, workArea, obstacles); break;
                case PetState.Idle: UpdateIdle(dt, workArea, obstacles); break;
            }
        }

        private static List<WRect> ClipToWorkArea(IReadOnlyList<WRect> obstacles, WRect workArea)
        {
            var result = new List<WRect>(obstacles.Count);
            foreach (var r in obstacles)
            {
                var clipped = WRect.Intersect(r, workArea);
                if (!clipped.IsEmpty && clipped.Width > 30 && clipped.Height > 16)
                {
                    result.Add(clipped);
                }
            }
            return result;
        }

        private void UpdateWalking(double dt, WRect workArea, List<WRect> obstacles)
        {
            // The platform we think we're on may have moved or vanished since
            // the last obstacle scan -- re-validate every frame.
            var support = FindPlatformAt(X, Y, workArea, obstacles);
            if (support is null || Math.Abs(support.Value.y - Y) > 6)
            {
                BeginFalling();
                return;
            }
            _platformLeft = support.Value.left;
            _platformRight = support.Value.right;
            _platformY = support.Value.y;
            Y = _platformY;

            FacingRight = _direction > 0;
            double nextX = X + _direction * WalkSpeed * dt;
            double aheadX = X + _direction * LookAhead;

            if (_decisionCooldown <= 0)
            {
                var wall = FindWallAhead(aheadX, Y, obstacles, workArea);
                bool atPlatformEdge = _direction > 0
                    ? aheadX >= _platformRight
                    : aheadX <= _platformLeft;

                if (wall is not null)
                {
                    DecideAtWall(wall.Value.x, wall.Value.rect);
                    return;
                }
                if (atPlatformEdge)
                {
                    DecideAtPlatformEdge(workArea);
                    return;
                }
            }

            X = Clamp(nextX, workArea.Left, workArea.Right);
            AdvanceGait(dt, 1.0);
            MaybeGoIdle(dt);
        }

        private void DecideAtWall(double wallX, WRect wallRect)
        {
            _decisionCooldown = 0.5;
            double roll = _rng.NextDouble();
            if (roll < 0.35 || wallRect.Top >= Y - 24)
            {
                // Turn around -- either by choice, or because the wall is too
                // low to climb (its top is at/near the ground already).
                _direction *= -1;
                return;
            }
            // Climb up this wall to reach its top.
            _wallX = wallX;
            _climbAxis = ClimbAxis.Up;
            State = PetState.Climbing;
        }

        private void DecideAtPlatformEdge(WRect workArea)
        {
            _decisionCooldown = 0.5;
            bool onFloor = _platformY >= workArea.Bottom - 2;
            double roll = _rng.NextDouble();
            if (onFloor || roll < 0.5)
            {
                _direction *= -1;
                return;
            }
            // Climb down the edge we're standing on to whatever is below.
            _wallX = X;
            _climbAxis = ClimbAxis.Down;
            State = PetState.Climbing;
        }

        private void UpdateClimbing(double dt, WRect workArea, List<WRect> obstacles)
        {
            X = _wallX;
            TiltDegrees = _climbAxis == ClimbAxis.Up ? -90 : 90;
            FacingRight = true;

            if (_climbAxis == ClimbAxis.Up)
            {
                var wall = FindWallAhead(X, Y - 1, obstacles, workArea, exactColumn: true);
                double targetY = wall?.rect.Top ?? workArea.Top;
                Y -= ClimbSpeed * dt;
                AdvanceGait(dt, 0.8);
                if (Y <= targetY)
                {
                    Y = targetY;
                    LandOnPlatform(workArea, obstacles);
                }
            }
            else
            {
                var below = FindPlatformAt(X, Y + PetHeight, workArea, obstacles) ?? FindPlatformAt(X, workArea.Bottom, workArea, obstacles);
                double targetY = below?.y ?? workArea.Bottom;
                Y += ClimbSpeed * dt;
                AdvanceGait(dt, 0.8);
                if (Y >= targetY)
                {
                    Y = targetY;
                    LandOnPlatform(workArea, obstacles);
                }
            }
        }

        private void LandOnPlatform(WRect workArea, List<WRect> obstacles)
        {
            TiltDegrees = 0;
            var support = FindPlatformAt(X, Y, workArea, obstacles);
            if (support is null)
            {
                BeginFalling();
                return;
            }
            _platformLeft = support.Value.left;
            _platformRight = support.Value.right;
            _platformY = support.Value.y;
            Y = _platformY;
            State = PetState.Walking;
        }

        private void UpdateFalling(double dt, WRect workArea, List<WRect> obstacles)
        {
            TiltDegrees = 0;
            var support = FindPlatformAt(X, Y, workArea, obstacles);
            double targetY = support?.y ?? workArea.Bottom;
            Y = Math.Min(targetY, Y + FallSpeed * dt);
            AdvanceGait(dt, 0);
            if (Y >= targetY)
            {
                LandOnPlatform(workArea, obstacles);
            }
        }

        private void UpdateIdle(double dt, WRect workArea, List<WRect> obstacles)
        {
            _idleTimer -= dt;
            double phaseSpeed = Activity switch
            {
                PetActivity.Squat => 4.4,
                PetActivity.DumbbellCurl => 6.6,
                PetActivity.Wave => 3.0,
                PetActivity.JumpingJack => 5.2,
                PetActivity.Stretch => 1.0,
                PetActivity.Eat => 2.4,
                PetActivity.ThrowMoney => 4.6,
                _ => 0,
            };
            ActivityPhase += dt * phaseSpeed;
            AdvanceGait(dt, 0);
            if (_idleTimer <= 0)
            {
                Activity = PetActivity.None;
                State = PetState.Walking;
            }
        }

        private void MaybeGoIdle(double dt)
        {
            if (_rng.NextDouble() < dt * 0.06)
            {
                BeginIdle();
            }
            else if (_rng.NextDouble() < dt * 0.02)
            {
                _direction *= -1;
            }
        }

        /// Immediately interrupts normal walking/idling and performs one of
        /// the idle vignettes (never the plain idle sway), for click-to-play.
        /// Ignored while climbing or falling, where forcing a grounded pose
        /// would look broken.
        public void TriggerActivity()
        {
            if (State != PetState.Walking && State != PetState.Idle) return;
            BeginIdle(excludeNone: true);
        }

        private void BeginIdle(bool excludeNone = false)
        {
            double roll = excludeNone ? 0.10 + _rng.NextDouble() * 0.90 : _rng.NextDouble();
            if (roll < 0.10)
            {
                Activity = PetActivity.None;
                _idleTimer = 1 + _rng.NextDouble() * 2.0;
            }
            else if (roll < 0.25)
            {
                Activity = PetActivity.Squat;
                _idleTimer = 2.6 + _rng.NextDouble() * 2.2;
            }
            else if (roll < 0.40)
            {
                Activity = PetActivity.DumbbellCurl;
                _idleTimer = 2.4 + _rng.NextDouble() * 2.4;
            }
            else if (roll < 0.53)
            {
                Activity = PetActivity.Wave;
                _idleTimer = 1.8 + _rng.NextDouble() * 1.6;
            }
            else if (roll < 0.66)
            {
                Activity = PetActivity.JumpingJack;
                _idleTimer = 2.8 + _rng.NextDouble() * 2.0;
            }
            else if (roll < 0.79)
            {
                Activity = PetActivity.Stretch;
                _idleTimer = 3.0 + _rng.NextDouble() * 2.0;
            }
            else if (roll < 0.92)
            {
                Activity = PetActivity.Eat;
                Food = _rng.NextDouble() < 0.5 ? FoodKind.Watermelon : FoodKind.Pizza;
                _idleTimer = 3.2 + _rng.NextDouble() * 2.4;
            }
            else
            {
                Activity = PetActivity.ThrowMoney;
                _idleTimer = 2.6 + _rng.NextDouble() * 2.0;
            }
            ActivityPhase = 0;
            State = PetState.Idle;
        }

        private void BeginFalling()
        {
            TiltDegrees = 0;
            State = PetState.Falling;
        }

        private void AdvanceGait(double dt, double strength)
        {
            GaitStrength = strength;
            if (strength > 0)
            {
                GaitPhase += dt * GaitCycleSpeed;
            }
        }

        /// Finds the highest surface at or below `fromY` that spans column x:
        /// either a window's top edge, or the desktop floor as a fallback.
        private (double y, double left, double right)? FindPlatformAt(double x, double fromY, WRect workArea, List<WRect> obstacles)
        {
            (double y, double left, double right)? best = null;
            foreach (var r in obstacles)
            {
                if (x < r.Left || x > r.Right) continue;
                if (r.Top < fromY - 4) continue; // surface must be at/below current position
                if (best is null || r.Top < best.Value.y)
                {
                    best = (r.Top, r.Left, r.Right);
                }
            }
            if (workArea.Bottom >= fromY - 4 && (best is null || workArea.Bottom < best.Value.y))
            {
                best = (workArea.Bottom, workArea.Left, workArea.Right);
            }
            return best;
        }

        /// Looks for a vertical wall (window side edge) between the pet's feet
        /// and head that sits at column `x`, returning the wall's x position.
        private (double x, WRect rect)? FindWallAhead(double x, double footY, List<WRect> obstacles, WRect workArea, bool exactColumn = false)
        {
            (double x, WRect rect)? best = null;
            foreach (var r in obstacles)
            {
                if (r.Bottom < footY - 6) continue;       // doesn't reach down to our feet
                if (r.Top > footY - 20) continue;          // too short to be worth climbing
                if (r.Top < workArea.Top) continue;

                if (exactColumn)
                {
                    if (Math.Abs(r.Left - x) < 3 || Math.Abs(r.Right - x) < 3)
                    {
                        double wx = Math.Abs(r.Left - x) < 3 ? r.Left : r.Right;
                        if (best is null || r.Top < best.Value.rect.Top) best = (wx, r);
                    }
                    continue;
                }

                if (_direction > 0 && r.Left >= x - 2 && r.Left <= x + LookAhead + 2)
                {
                    if (r.Left <= workArea.Left + ScreenEdgeMargin) continue; // don't scale the screen's own edge
                    if (best is null || r.Left < best.Value.x) best = (r.Left, r);
                }
                else if (_direction < 0 && r.Right <= x + 2 && r.Right >= x - LookAhead - 2)
                {
                    if (r.Right >= workArea.Right - ScreenEdgeMargin) continue;
                    if (best is null || r.Right > best.Value.x) best = (r.Right, r);
                }
            }
            return best;
        }

        private static double Clamp(double v, double min, double max) => Math.Max(min, Math.Min(max, v));
    }
}
