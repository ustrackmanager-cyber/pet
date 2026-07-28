using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;

namespace DesktopPet
{
    /// Renders one frame of the pet into an ARGB bitmap: the user's cropped
    /// photo (head + neck + shoulders) sits on top of a procedurally drawn
    /// body -- a filled torso with real height plus four two-segment limbs
    /// (upper/lower arm with an elbow, thigh/shin with a knee), dressed in a
    /// plain white tracksuit (three stripes down each sleeve/leg and torso
    /// side seam, a center zipper line, sneakers) so poses read as an actual
    /// dressed person rather than sticks radiating from a point. There's no
    /// full-body photo to draw from, so the whole body is a simple cartoon
    /// shape, with bare hands colored from a skin tone sampled off the photo.
    internal sealed class PetRenderer : IDisposable
    {
        public const int CanvasWidth = 220;
        public const int CanvasHeight = 284;

        private const float ImageDisplayWidth = 140;
        private const float ImageDisplayHeight = ImageDisplayWidth * 402f / 320f; // 176.4
        private const float ImageLeft = (CanvasWidth - ImageDisplayWidth) / 2f;
        private const float ImageTop = 6;

        // Shoulders sit right at the bottom of the cropped photo; the hip
        // line is a real torso-height below that (not a few px away), so the
        // body reads as a chest/abdomen rather than a flat slab the limbs
        // dangle off of.
        private const float TorsoHeight = 34;
        private const float LegLength = 50;
        private const float ShoulderY = ImageTop + ImageDisplayHeight - 6;
        private const float HipY = ShoulderY + TorsoHeight;

        private static readonly PointF ShoulderL = new(ImageLeft + 22, ShoulderY);
        private static readonly PointF ShoulderR = new(ImageLeft + ImageDisplayWidth - 22, ShoulderY);
        private static readonly PointF HipL = new(ImageLeft + 40, HipY);
        private static readonly PointF HipR = new(ImageLeft + ImageDisplayWidth - 40, HipY);

        /// Y (canvas-local) where hands/feet touch the surface the pet is
        /// standing on. Also doubles as the pet's approximate standing
        /// height when checking whether a window blocks its path.
        public const double GroundY = HipY + LegLength;

        private const float Stride = 24;
        private const float Lift = 16;

        private static readonly Color SuitColor = Color.FromArgb(255, 0xF6, 0xF6, 0xF3);
        private static readonly Color SuitOutline = Color.FromArgb(255, 0xC9, 0xC7, 0xC0);
        private static readonly Color StripeColor = Color.FromArgb(255, 0x1C, 0x1C, 0x1E);
        private static readonly Color SoleColor = Color.FromArgb(255, 0x2A, 0x2A, 0x2C);
        private static readonly Color DumbbellBarColor = Color.FromArgb(255, 0x55, 0x55, 0x58);
        private static readonly Color DumbbellPlateColor = Color.FromArgb(255, 0x33, 0x33, 0x36);

        private enum LimbEnd { Hand, Foot }

        private readonly Bitmap _headSprite;
        private readonly Color _skinColor;
        private readonly Pen _limbPen = new(SuitColor, 12.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        private readonly SolidBrush _clothBrush = new(SuitColor);
        private readonly SolidBrush _jointBrush = new(SuitColor);
        private readonly Pen _jointPen = new(SuitOutline, 0.75f);
        private readonly SolidBrush _skinBrush;
        private readonly Pen _stripePen = new(StripeColor, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        private readonly SolidBrush _soleBrush = new(SoleColor);
        private readonly Pen _dumbbellBarPen = new(DumbbellBarColor, 3) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        private readonly SolidBrush _dumbbellPlateBrush = new(DumbbellPlateColor);

        public PetRenderer()
        {
            _headSprite = LoadEmbeddedSprite();
            _skinColor = SampleSkinTone(_headSprite);
            _skinBrush = new SolidBrush(_skinColor);
        }

        private static Bitmap LoadEmbeddedSprite()
        {
            var asm = Assembly.GetExecutingAssembly();
            string? name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("pet_face.png", StringComparison.OrdinalIgnoreCase));
            if (name is null)
            {
                throw new FileNotFoundException("Embedded pet_face.png resource not found.");
            }
            using Stream stream = asm.GetManifestResourceStream(name)!;
            return new Bitmap(stream);
        }

        /// Averages a small patch near the vertical center of the head
        /// sprite (cheek/chin skin) so bare hands are colored to roughly
        /// match the pet's own skin tone instead of a generic default.
        private static Color SampleSkinTone(Bitmap sprite)
        {
            int w = sprite.Width, h = sprite.Height;
            int sampleY = Math.Clamp((int)(h * 0.55), 0, h - 1);
            long r = 0, g = 0, b = 0, n = 0;
            for (int dx = -w / 10; dx <= w / 10; dx += 2)
            {
                int x = Math.Clamp(w / 2 + dx, 0, w - 1);
                Color p = sprite.GetPixel(x, sampleY);
                if (p.A < 200) continue;
                r += p.R; g += p.G; b += p.B; n++;
            }
            if (n == 0) return Color.FromArgb(255, 0xE0, 0xB8, 0x94);
            return Color.FromArgb(255, (int)(r / n), (int)(g / n), (int)(b / n));
        }

        /// phase: radians, advances over time proportional to movement speed.
        /// gaitStrength: 0 = standing still, 1 = full running/crawling gait.
        /// activity/activityPhase: idle-only vignette (squats, curls, waving,
        /// jumping jacks, stretching) that overrides the locomotion pose
        /// while gaitStrength is 0.
        /// Draws into `target`, which must be CanvasWidth x CanvasHeight.
        public void RenderFrame(Bitmap target, double phase, double gaitStrength, double tiltDegrees, bool facingRight,
            PetActivity activity, double activityPhase)
        {
            using var g = Graphics.FromImage(target);
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            g.TranslateTransform(CanvasWidth / 2f, CanvasHeight / 2f);
            g.RotateTransform((float)tiltDegrees);
            g.ScaleTransform(facingRight ? 1 : -1, 1);
            g.TranslateTransform(-CanvasWidth / 2f, -CanvasHeight / 2f);

            bool grounded = Math.Abs(tiltDegrees) < 1;
            float headDropY = 0;
            if (grounded && activity == PetActivity.Squat)
            {
                headDropY = DrawSquat(g, activityPhase);
            }
            else if (grounded && activity == PetActivity.DumbbellCurl)
            {
                DrawDumbbellCurl(g, activityPhase);
            }
            else if (grounded && activity == PetActivity.Wave)
            {
                DrawWave(g, activityPhase);
            }
            else if (grounded && activity == PetActivity.JumpingJack)
            {
                DrawJumpingJack(g, activityPhase);
            }
            else if (grounded && activity == PetActivity.Stretch)
            {
                DrawStretch(g, activityPhase);
            }
            else
            {
                DrawLocomotion(g, phase, gaitStrength, grounded);
            }

            g.DrawImage(_headSprite, new RectangleF(ImageLeft, ImageTop + headDropY, ImageDisplayWidth, ImageDisplayHeight));
        }

        /// Running (on the floor), crawling (climbing a window edge with the
        /// whole pose rotated 90 degrees by the caller) and falling all share
        /// this gait: opposite-phase limb sweep with knees/elbows that bend
        /// more the higher a limb is lifted, plus a forward torso lean that
        /// only kicks in once the gait is at full running strength.
        private void DrawLocomotion(Graphics g, double phase, double gaitStrength, bool grounded)
        {
            float lean = grounded ? (float)(7 * gaitStrength) : 0;
            var sl = new PointF(ShoulderL.X + lean, ShoulderL.Y);
            var sr = new PointF(ShoulderR.X + lean, ShoulderR.Y);
            DrawTorso(g, sl, sr, HipL, HipR);

            DrawGaitLeg(g, HipL, phase + Math.PI, gaitStrength);
            DrawGaitLeg(g, HipR, phase, gaitStrength);
            DrawGaitArm(g, sl, phase, gaitStrength);
            DrawGaitArm(g, sr, phase + Math.PI, gaitStrength);
        }

        /// A leg's foot sweeps forward/back near ground level, lifting
        /// slightly on the forward part of its swing, with the knee bending
        /// more sharply the higher the foot is currently lifted.
        private void DrawGaitLeg(Graphics g, PointF hip, double phase, double gaitStrength)
        {
            double sweep = Stride * Math.Cos(phase) * gaitStrength;
            double swing = Math.Max(0, Math.Sin(phase)) * Lift * gaitStrength;
            var foot = new PointF((float)(hip.X + sweep), (float)(GroundY - swing));

            float liftFrac = Lift <= 0 ? 0 : (float)(swing / Lift);
            float bendOut = 6f + 12f * liftFrac;

            DrawBentLimb(g, hip, foot, bendOut, LimbEnd.Foot, bendAlong: 0.52f);
        }

        /// An arm pumps like a pendulum hinged at the shoulder -- the hand
        /// stays roughly at hip height, swinging forward/back with the
        /// opposite-side leg, instead of reaching all the way down to the
        /// ground (which is what made the limbs read as four legs rather
        /// than arms + legs).
        private void DrawGaitArm(Graphics g, PointF shoulder, double phase, double gaitStrength)
        {
            const float ArmLength = 36f;
            const float SwingAmplitude = 0.6f; // radians
            double angle = SwingAmplitude * Math.Cos(phase) * gaitStrength;
            var hand = new PointF(
                (float)(shoulder.X + ArmLength * Math.Sin(angle)),
                (float)(shoulder.Y + ArmLength * Math.Cos(angle)));

            float bendOut = 5f + 6f * (float)Math.Abs(Math.Sin(phase)) * (float)gaitStrength;
            DrawBentLimb(g, shoulder, hand, -bendOut, LimbEnd.Hand, bendAlong: 0.48f);
        }

        /// Crouches the whole upper body (torso + head, rigidly) down toward
        /// the feet, which stay planted in a slightly wider-than-normal
        /// stance, and rests the hands on the knees, like a goblet squat.
        /// Returns how far the head sprite should be nudged down to stay
        /// attached to the sinking torso.
        private float DrawSquat(Graphics g, double activityPhase)
        {
            const float MaxDrop = 34f;
            float depth = (float)((1 - Math.Cos(activityPhase)) / 2); // 0..1..0
            float bodyDrop = MaxDrop * depth;

            var sl = new PointF(ShoulderL.X, ShoulderL.Y + bodyDrop);
            var sr = new PointF(ShoulderR.X, ShoulderR.Y + bodyDrop);
            var hipL = new PointF(HipL.X, HipL.Y + bodyDrop);
            var hipR = new PointF(HipR.X, HipR.Y + bodyDrop);
            DrawTorso(g, sl, sr, hipL, hipR);

            var footL = new PointF(HipL.X - 10, (float)GroundY);
            var footR = new PointF(HipR.X + 10, (float)GroundY);

            float kneeBendOut = 10f + 14f * depth;
            const float KneeAlong = 0.5f;
            PointF kneeL = BentJoint(hipL, footL, -kneeBendOut, KneeAlong);
            PointF kneeR = BentJoint(hipR, footR, kneeBendOut, KneeAlong);
            DrawLimbThroughJoint(g, hipL, kneeL, footL, LimbEnd.Foot);
            DrawLimbThroughJoint(g, hipR, kneeR, footR, LimbEnd.Foot);

            DrawBentLimb(g, sl, kneeL, -3f, LimbEnd.Hand);
            DrawBentLimb(g, sr, kneeR, 3f, LimbEnd.Hand);

            return bodyDrop;
        }

        /// Standing still with straight legs, curling both hands from hip
        /// height up toward the shoulders and back down, each holding a
        /// small dumbbell.
        private void DrawDumbbellCurl(Graphics g, double activityPhase)
        {
            DrawTorso(g, ShoulderL, ShoulderR, HipL, HipR);

            var footL = new PointF(HipL.X, (float)GroundY);
            var footR = new PointF(HipR.X, (float)GroundY);
            DrawBentLimb(g, HipL, footL, 0, LimbEnd.Foot);
            DrawBentLimb(g, HipR, footR, 0, LimbEnd.Foot);

            float curl = (float)((1 - Math.Cos(activityPhase)) / 2); // 0 = arm down, 1 = curled up
            DrawCurlArm(g, ShoulderL, curl, mirror: -1);
            DrawCurlArm(g, ShoulderR, curl, mirror: 1);
        }

        private void DrawCurlArm(Graphics g, PointF shoulder, float curl, int mirror)
        {
            var elbow = new PointF(shoulder.X - 3 * mirror, shoulder.Y + 22);
            const float ForearmLen = 24f;
            double thetaDeg = -150 * curl; // 0 = hanging straight down, negative rotates the hand up and inward
            double thetaRad = thetaDeg * Math.PI / 180;
            var hand = new PointF(
                (float)(elbow.X + mirror * ForearmLen * Math.Sin(-thetaRad)),
                (float)(elbow.Y + ForearmLen * Math.Cos(thetaRad)));

            g.DrawLine(_limbPen, shoulder, elbow);
            g.DrawLine(_limbPen, elbow, hand);
            DrawStripes(g, shoulder, elbow);
            DrawStripes(g, elbow, hand);
            DrawJoint(g, elbow, _jointBrush, 6.5f);
            DrawJoint(g, hand, _skinBrush, 5.5f);
            DrawDumbbell(g, hand);
        }

        /// Stands still, raises one arm and wiggles the hand side to side in
        /// a greeting wave while the other arm hangs relaxed.
        private void DrawWave(Graphics g, double activityPhase)
        {
            DrawTorso(g, ShoulderL, ShoulderR, HipL, HipR);

            var footL = new PointF(HipL.X, (float)GroundY);
            var footR = new PointF(HipR.X, (float)GroundY);
            DrawBentLimb(g, HipL, footL, 0, LimbEnd.Foot);
            DrawBentLimb(g, HipR, footR, 0, LimbEnd.Foot);

            DrawSwingArm(g, ShoulderL, 0.18, mirror: -1, armLen: 34, elbowBend: 4f);

            double wiggle = 0.3 * Math.Sin(activityPhase * 5.0);
            DrawSwingArm(g, ShoulderR, 2.55 + wiggle, mirror: 1, armLen: 32, elbowBend: -8f);
        }

        /// Both arms swing together from hanging at the sides up overhead
        /// while the stance widens and narrows in sync -- a jumping jack.
        private void DrawJumpingJack(Graphics g, double activityPhase)
        {
            DrawTorso(g, ShoulderL, ShoulderR, HipL, HipR);

            float t = (float)((1 - Math.Cos(activityPhase)) / 2); // 0..1..0

            float legSpread = 6f + 22f * t;
            var footL = new PointF(HipL.X - legSpread, (float)GroundY);
            var footR = new PointF(HipR.X + legSpread, (float)GroundY);
            DrawBentLimb(g, HipL, footL, -4f * t, LimbEnd.Foot);
            DrawBentLimb(g, HipR, footR, 4f * t, LimbEnd.Foot);

            double armAngle = 0.25 + t * (Math.PI - 0.6);
            DrawSwingArm(g, ShoulderL, armAngle, mirror: -1, armLen: 40, elbowBend: 3f);
            DrawSwingArm(g, ShoulderR, armAngle, mirror: 1, armLen: 40, elbowBend: -3f);
        }

        /// Both arms reach straight overhead and hold, swaying gently side
        /// to side with the torso, like a slow full-body stretch.
        private void DrawStretch(Graphics g, double activityPhase)
        {
            float sway = (float)Math.Sin(activityPhase * 0.9);

            var sl = new PointF(ShoulderL.X + sway * 4f, ShoulderL.Y);
            var sr = new PointF(ShoulderR.X + sway * 4f, ShoulderR.Y);
            DrawTorso(g, sl, sr, HipL, HipR);

            var footL = new PointF(HipL.X - 4, (float)GroundY);
            var footR = new PointF(HipR.X + 4, (float)GroundY);
            DrawBentLimb(g, HipL, footL, 0, LimbEnd.Foot);
            DrawBentLimb(g, HipR, footR, 0, LimbEnd.Foot);

            double armAngle = Math.PI - 0.2 + sway * 0.12;
            DrawSwingArm(g, sl, armAngle, mirror: -1, armLen: 42, elbowBend: 1.5f);
            DrawSwingArm(g, sr, armAngle, mirror: 1, armLen: 42, elbowBend: -1.5f);
        }

        /// Straight-ish arm swing used by the non-gait idle vignettes: the
        /// hand sweeps on a fixed-radius arc from the shoulder, where
        /// angleFromDown=0 hangs straight down, pi/2 points out to the side,
        /// and pi points straight up overhead. `mirror` picks which side the
        /// arm swings out to (-1 left, +1 right).
        private void DrawSwingArm(Graphics g, PointF shoulder, double angleFromDown, float mirror, float armLen, float elbowBend)
        {
            var hand = new PointF(
                (float)(shoulder.X + mirror * armLen * Math.Sin(angleFromDown)),
                (float)(shoulder.Y + armLen * Math.Cos(angleFromDown)));
            DrawBentLimb(g, shoulder, hand, elbowBend, LimbEnd.Hand);
        }

        private void DrawDumbbell(Graphics g, PointF hand)
        {
            const float barHalf = 8f, plateR = 5f;
            g.DrawLine(_dumbbellBarPen, hand.X - barHalf, hand.Y, hand.X + barHalf, hand.Y);
            g.FillEllipse(_dumbbellPlateBrush, hand.X - barHalf - plateR, hand.Y - plateR, plateR * 2, plateR * 2);
            g.FillEllipse(_dumbbellPlateBrush, hand.X + barHalf - plateR, hand.Y - plateR, plateR * 2, plateR * 2);
        }

        /// A soft-cornered quad across the four given corners, standing in
        /// for the tracksuit jacket torso so limbs read as attached to a
        /// body instead of floating from empty space. Callers pass the
        /// actual corner points (already shifted for lean/squat) so the
        /// shape stays rigid. A center zipper line and two side stripes
        /// (continuing the sleeve/leg stripe theme up the jacket) sit on top.
        private void DrawTorso(Graphics g, PointF shoulderL, PointF shoulderR, PointF hipL, PointF hipR)
        {
            Span<PointF> pts = stackalloc PointF[4] { shoulderL, shoulderR, hipR, hipL };
            using var path = new GraphicsPath();
            path.AddClosedCurve(pts.ToArray(), 0.15f);
            g.FillPath(_clothBrush, path);
            g.DrawPath(_jointPen, path);

            DrawSideStripes(g, shoulderL, hipL, inward: 1f);
            DrawSideStripes(g, shoulderR, hipR, inward: -1f);

            var neck = new PointF((shoulderL.X + shoulderR.X) / 2f, shoulderL.Y);
            var hem = new PointF((hipL.X + hipR.X) / 2f, (hipL.Y + hipR.Y) / 2f);
            g.DrawLine(_stripePen, neck, hem);
        }

        /// Three stripes running down a near-vertical torso edge, offset
        /// inward (toward the body's centerline) by increasing amounts so
        /// they land on the filled shape instead of outside its silhouette.
        private void DrawSideStripes(Graphics g, PointF a, PointF b, float inward)
        {
            ReadOnlySpan<float> offsets = stackalloc float[] { 3f, 6.5f, 10f };
            foreach (float off in offsets)
            {
                g.DrawLine(_stripePen, a.X + off * inward, a.Y, b.X + off * inward, b.Y);
            }
        }

        /// The classic three parallel stripes along a limb segment, offset
        /// perpendicular to it so they sit within the fabric-colored stroke.
        private void DrawStripes(Graphics g, PointF a, PointF b)
        {
            float dx = b.X - a.X, dy = b.Y - a.Y;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len < 4f) return;
            float ux = dx / len, uy = dy / len;
            float px = -uy, py = ux;

            const float Inset = 2.5f;
            var a2 = new PointF(a.X + ux * Inset, a.Y + uy * Inset);
            var b2 = new PointF(b.X - ux * Inset, b.Y - uy * Inset);

            ReadOnlySpan<float> offsets = stackalloc float[] { -3.4f, 0f, 3.4f };
            foreach (float off in offsets)
            {
                g.DrawLine(_stripePen, a2.X + px * off, a2.Y + py * off, b2.X + px * off, b2.Y + py * off);
            }
        }

        /// A simple sneaker at a fixed forward-pointing orientation
        /// (independent of the shin's current angle, like a real ankle
        /// stays roughly flat) with a dark sole.
        private void DrawSneaker(Graphics g, PointF ankle)
        {
            const float ToeLen = 14f, HeelLen = 5f, Height = 8f;
            float top = ankle.Y - Height * 0.4f;
            float bottom = ankle.Y + Height * 0.6f;
            float left = ankle.X - HeelLen;
            float right = ankle.X + ToeLen;

            Span<PointF> pts = stackalloc PointF[4]
            {
                new(left, top), new(right, top), new(right, bottom), new(left, bottom)
            };
            using var path = new GraphicsPath();
            path.AddClosedCurve(pts.ToArray(), 0.3f);
            g.FillPath(_clothBrush, path);
            g.DrawPath(_jointPen, path);

            g.FillEllipse(_soleBrush, left - 1, bottom - 3f, (right - left) + 2, 4.5f);
            g.DrawLine(_stripePen, ankle.X - 1, top + 1.5f, right - 3, ankle.Y - 0.5f);
        }

        /// Draws a two-segment limb (anchor -> joint -> end) where the joint
        /// is offset perpendicular to the anchor-end line by `bendOut`
        /// pixels, giving an elbow/knee bend instead of a straight stick.
        private void DrawBentLimb(Graphics g, PointF anchor, PointF end, float bendOut, LimbEnd endKind, float bendAlong = 0.5f)
        {
            PointF joint = BentJoint(anchor, end, bendOut, bendAlong);
            DrawLimbThroughJoint(g, anchor, joint, end, endKind);
        }

        private void DrawLimbThroughJoint(Graphics g, PointF anchor, PointF joint, PointF end, LimbEnd endKind)
        {
            g.DrawLine(_limbPen, anchor, joint);
            g.DrawLine(_limbPen, joint, end);
            DrawStripes(g, anchor, joint);
            DrawStripes(g, joint, end);
            DrawJoint(g, joint, _jointBrush, 6.5f);

            if (endKind == LimbEnd.Hand)
            {
                DrawJoint(g, end, _skinBrush, 5.5f);
            }
            else
            {
                DrawSneaker(g, end);
            }
        }

        private static PointF BentJoint(PointF anchor, PointF end, float bendOut, float bendAlong)
        {
            float mx = anchor.X + (end.X - anchor.X) * bendAlong;
            float my = anchor.Y + (end.Y - anchor.Y) * bendAlong;
            float dx = end.X - anchor.X, dy = end.Y - anchor.Y;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.5f) return new PointF(mx, my);
            float px = -dy / len, py = dx / len;
            return new PointF(mx + px * bendOut, my + py * bendOut);
        }

        private static void DrawJoint(Graphics g, PointF at, SolidBrush brush, float radius)
        {
            g.FillEllipse(brush, at.X - radius, at.Y - radius, radius * 2, radius * 2);
        }

        public void Dispose()
        {
            _headSprite.Dispose();
            _limbPen.Dispose();
            _clothBrush.Dispose();
            _jointBrush.Dispose();
            _jointPen.Dispose();
            _skinBrush.Dispose();
            _stripePen.Dispose();
            _soleBrush.Dispose();
            _dumbbellBarPen.Dispose();
            _dumbbellPlateBrush.Dispose();
        }
    }
}
