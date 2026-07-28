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
    /// (upper/lower arm with an elbow, thigh/shin with a knee) so poses read
    /// as an actual person rather than sticks radiating from a point. There's
    /// no full-body photo to draw from, so the body is a simple cartoon shape
    /// colored to match the turtleneck, with hand/foot ends colored from a
    /// skin tone sampled off the photo itself.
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

        private static readonly Color LimbColor = Color.FromArgb(255, 0xF3, 0xF2, 0xEE);
        private static readonly Color LimbOutline = Color.FromArgb(255, 0xC9, 0xC7, 0xC0);
        private static readonly Color DumbbellBarColor = Color.FromArgb(255, 0x55, 0x55, 0x58);
        private static readonly Color DumbbellPlateColor = Color.FromArgb(255, 0x33, 0x33, 0x36);

        private readonly Bitmap _headSprite;
        private readonly Color _skinColor;
        private readonly Pen _limbPen = new(LimbColor, 11) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        private readonly SolidBrush _clothBrush = new(LimbColor);
        private readonly SolidBrush _jointBrush = new(LimbColor);
        private readonly Pen _jointPen = new(LimbOutline, 0.75f);
        private readonly SolidBrush _skinBrush;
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
        /// sprite (cheek/chin skin) so hands and feet are colored to
        /// roughly match the pet's own skin tone instead of a generic
        /// default.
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
        /// activity/activityPhase: idle-only vignette (squats, dumbbell curls)
        /// that overrides the locomotion pose while gaitStrength is 0.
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

            DrawBentLimb(g, hip, foot, bendOut, _skinBrush, 6f, bendAlong: 0.52f);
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
            DrawBentLimb(g, shoulder, hand, -bendOut, _skinBrush, 6f, bendAlong: 0.48f);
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
            DrawLimbThroughJoint(g, hipL, kneeL, footL, _skinBrush, 6f);
            DrawLimbThroughJoint(g, hipR, kneeR, footR, _skinBrush, 6f);

            DrawBentLimb(g, sl, kneeL, -3f, _skinBrush, 5.5f);
            DrawBentLimb(g, sr, kneeR, 3f, _skinBrush, 5.5f);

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
            DrawBentLimb(g, HipL, footL, 0, _skinBrush, 6f);
            DrawBentLimb(g, HipR, footR, 0, _skinBrush, 6f);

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
            DrawJoint(g, elbow, _jointBrush, 6f);
            DrawJoint(g, hand, _skinBrush, 6f);
            DrawDumbbell(g, hand);
        }

        private void DrawDumbbell(Graphics g, PointF hand)
        {
            const float barHalf = 8f, plateR = 5f;
            g.DrawLine(_dumbbellBarPen, hand.X - barHalf, hand.Y, hand.X + barHalf, hand.Y);
            g.FillEllipse(_dumbbellPlateBrush, hand.X - barHalf - plateR, hand.Y - plateR, plateR * 2, plateR * 2);
            g.FillEllipse(_dumbbellPlateBrush, hand.X + barHalf - plateR, hand.Y - plateR, plateR * 2, plateR * 2);
        }

        /// A soft-cornered quad across the four given corners, standing in
        /// for the torso so limbs read as attached to a body instead of
        /// floating from empty space. Callers pass the actual corner points
        /// (already shifted for lean/squat) so the shape stays rigid.
        private void DrawTorso(Graphics g, PointF shoulderL, PointF shoulderR, PointF hipL, PointF hipR)
        {
            Span<PointF> pts = stackalloc PointF[4] { shoulderL, shoulderR, hipR, hipL };
            using var path = new GraphicsPath();
            path.AddClosedCurve(pts.ToArray(), 0.15f);
            g.FillPath(_clothBrush, path);
            g.DrawPath(_jointPen, path);
        }

        /// Draws a two-segment limb (anchor -> joint -> end) where the joint
        /// is offset perpendicular to the anchor-end line by `bendOut`
        /// pixels, giving an elbow/knee bend instead of a straight stick.
        private void DrawBentLimb(Graphics g, PointF anchor, PointF end, float bendOut, SolidBrush endBrush, float endRadius, float bendAlong = 0.5f)
        {
            PointF joint = BentJoint(anchor, end, bendOut, bendAlong);
            DrawLimbThroughJoint(g, anchor, joint, end, endBrush, endRadius);
        }

        private void DrawLimbThroughJoint(Graphics g, PointF anchor, PointF joint, PointF end, SolidBrush endBrush, float endRadius)
        {
            g.DrawLine(_limbPen, anchor, joint);
            g.DrawLine(_limbPen, joint, end);
            DrawJoint(g, joint, _jointBrush, 6f);
            DrawJoint(g, end, endBrush, endRadius);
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
            _dumbbellBarPen.Dispose();
            _dumbbellPlateBrush.Dispose();
        }
    }
}
