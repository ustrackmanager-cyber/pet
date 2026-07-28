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
    /// body -- a filled torso with real height plus four two-segment limbs,
    /// each segment a tapered (wider-at-the-joint) filled shape rather than a
    /// uniform-width stick, dressed in a plain white shirt/sleeves, gray
    /// trousers and black shoes. There's no full-body photo to draw from, so
    /// the whole body is a simple cartoon shape, with bare hands colored
    /// from a skin tone sampled off the photo.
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
        private static readonly PointF WaistL = new((ShoulderL.X + HipL.X) / 2f - 3, (ShoulderY + HipY) / 2f);
        private static readonly PointF WaistR = new((ShoulderR.X + HipR.X) / 2f + 3, (ShoulderY + HipY) / 2f);

        /// Y (canvas-local) where hands/feet touch the surface the pet is
        /// standing on. Also doubles as the pet's approximate standing
        /// height when checking whether a window blocks its path.
        public const double GroundY = HipY + LegLength;

        private const float Stride = 24;
        private const float Lift = 16;

        private enum LimbKind { Arm, Leg }

        private static readonly Color ShirtColor = Color.FromArgb(255, 0xF7, 0xF7, 0xF4);
        private static readonly Color ShirtOutline = Color.FromArgb(255, 0xC7, 0xC5, 0xBE);
        private static readonly Color PantsColor = Color.FromArgb(255, 0x4B, 0x4F, 0x57);
        private static readonly Color PantsOutline = Color.FromArgb(255, 0x30, 0x33, 0x39);
        private static readonly Color ShoeColor = Color.FromArgb(255, 0x22, 0x22, 0x25);
        private static readonly Color ShoeOutline = Color.FromArgb(255, 0x10, 0x10, 0x12);
        private static readonly Color SoleColor = Color.FromArgb(255, 0x0E, 0x0E, 0x10);
        private static readonly Color DumbbellBarColor = Color.FromArgb(255, 0x55, 0x55, 0x58);
        private static readonly Color DumbbellPlateColor = Color.FromArgb(255, 0x33, 0x33, 0x36);

        private readonly Bitmap _headSprite;
        private readonly Color _skinColor;
        private readonly SolidBrush _shirtBrush = new(ShirtColor);
        private readonly Pen _shirtPen = new(ShirtOutline, 0.9f);
        private readonly SolidBrush _pantsBrush = new(PantsColor);
        private readonly Pen _pantsPen = new(PantsOutline, 0.9f);
        private readonly SolidBrush _shoeBrush = new(ShoeColor);
        private readonly Pen _shoePen = new(ShoeOutline, 0.9f);
        private readonly SolidBrush _soleBrush = new(SoleColor);
        private readonly SolidBrush _skinBrush;
        private readonly Pen _handOutlinePen;
        private readonly Pen _dumbbellBarPen = new(DumbbellBarColor, 3) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        private readonly SolidBrush _dumbbellPlateBrush = new(DumbbellPlateColor);

        public PetRenderer()
        {
            _headSprite = LoadEmbeddedSprite();
            _skinColor = SampleSkinTone(_headSprite);
            _skinBrush = new SolidBrush(_skinColor);
            _handOutlinePen = new Pen(Color.FromArgb(70, 0, 0, 0), 0.8f);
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
            PetActivity activity, double activityPhase, FoodKind food = FoodKind.Watermelon)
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
            else if (grounded && activity == PetActivity.Eat)
            {
                DrawEat(g, activityPhase, food);
            }
            else if (grounded && activity == PetActivity.ThrowMoney)
            {
                DrawThrowMoney(g, activityPhase);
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
        /// during the forward (recovery) half of its swing and staying
        /// grounded while it slides backward relative to the hip during the
        /// stance half -- a real gait, not a foot dragging forward on the
        /// ground and hopping backward through the air.
        private void DrawGaitLeg(Graphics g, PointF hip, double phase, double gaitStrength)
        {
            double sweep = Stride * Math.Cos(phase) * gaitStrength;
            double swing = Math.Max(0, -Math.Sin(phase)) * Lift * gaitStrength;
            var foot = new PointF((float)(hip.X + sweep), (float)(GroundY - swing));

            float liftFrac = Lift <= 0 ? 0 : (float)(swing / Lift);
            float bendOut = -(6f + 12f * liftFrac);

            DrawLimb(g, hip, foot, bendOut, LimbKind.Leg, bendAlong: 0.52f);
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
            DrawLimb(g, shoulder, hand, -bendOut, LimbKind.Arm, bendAlong: 0.48f);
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
            PointF kneeL = BentJoint(hipL, footL, kneeBendOut, KneeAlong);
            PointF kneeR = BentJoint(hipR, footR, -kneeBendOut, KneeAlong);
            DrawLimbSegments(g, hipL, kneeL, footL, LimbKind.Leg);
            DrawLimbSegments(g, hipR, kneeR, footR, LimbKind.Leg);

            DrawLimb(g, sl, kneeL, -3f, LimbKind.Arm);
            DrawLimb(g, sr, kneeR, 3f, LimbKind.Arm);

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
            DrawLimb(g, HipL, footL, 0, LimbKind.Leg);
            DrawLimb(g, HipR, footR, 0, LimbKind.Leg);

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

            DrawLimbSegments(g, shoulder, elbow, hand, LimbKind.Arm);
            DrawDumbbell(g, hand);
        }

        /// Stands still, raises one arm and wiggles the hand side to side in
        /// a greeting wave while the other arm hangs relaxed.
        private void DrawWave(Graphics g, double activityPhase)
        {
            DrawTorso(g, ShoulderL, ShoulderR, HipL, HipR);

            var footL = new PointF(HipL.X, (float)GroundY);
            var footR = new PointF(HipR.X, (float)GroundY);
            DrawLimb(g, HipL, footL, 0, LimbKind.Leg);
            DrawLimb(g, HipR, footR, 0, LimbKind.Leg);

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
            DrawLimb(g, HipL, footL, -4f * t, LimbKind.Leg);
            DrawLimb(g, HipR, footR, 4f * t, LimbKind.Leg);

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
            DrawLimb(g, HipL, footL, 0, LimbKind.Leg);
            DrawLimb(g, HipR, footR, 0, LimbKind.Leg);

            double armAngle = Math.PI - 0.2 + sway * 0.12;
            DrawSwingArm(g, sl, armAngle, mirror: -1, armLen: 42, elbowBend: 1.5f);
            DrawSwingArm(g, sr, armAngle, mirror: 1, armLen: 42, elbowBend: -1.5f);
        }

        /// Stands still, brings a snack up to mouth height and back down
        /// rhythmically with one arm while the other hangs relaxed.
        private void DrawEat(Graphics g, double activityPhase, FoodKind food)
        {
            DrawTorso(g, ShoulderL, ShoulderR, HipL, HipR);

            var footL = new PointF(HipL.X, (float)GroundY);
            var footR = new PointF(HipR.X, (float)GroundY);
            DrawLimb(g, HipL, footL, 0, LimbKind.Leg);
            DrawLimb(g, HipR, footR, 0, LimbKind.Leg);

            DrawSwingArm(g, ShoulderL, 0.15, mirror: -1, armLen: 34, elbowBend: 4f);

            float bite = (float)((1 - Math.Cos(activityPhase)) / 2); // 0..1..0
            double angle = 0.35 + bite * 1.5; // hip height up to near the mouth
            PointF hand = SwingHandPos(ShoulderR, angle, mirror: 1, armLen: 30);
            DrawLimb(g, ShoulderR, hand, -6f, LimbKind.Arm);

            if (food == FoodKind.Watermelon)
            {
                DrawWatermelonSlice(g, hand);
            }
            else
            {
                DrawPizzaSlice(g, hand);
            }
        }

        private void DrawWatermelonSlice(Graphics g, PointF at)
        {
            var apex = at;
            var edge1 = new PointF(at.X - 10f, at.Y - 11f);
            var arcMid = new PointF(at.X - 2f, at.Y - 19f);
            var edge2 = new PointF(at.X + 8f, at.Y - 13f);

            Span<PointF> pts = stackalloc PointF[4] { apex, edge1, arcMid, edge2 };
            using var path = new GraphicsPath();
            path.AddPolygon(pts.ToArray());
            using var fleshBrush = new SolidBrush(Color.FromArgb(255, 0xE9, 0x4E, 0x5A));
            using var fleshPen = new Pen(Color.FromArgb(255, 0xB5, 0x2A, 0x35), 1f);
            g.FillPath(fleshBrush, path);
            g.DrawPath(fleshPen, path);

            using var rindPen = new Pen(Color.FromArgb(255, 0x3E, 0x8E, 0x3F), 3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(rindPen, edge1, arcMid);
            g.DrawLine(rindPen, arcMid, edge2);

            using var seedBrush = new SolidBrush(Color.FromArgb(255, 0x2B, 0x1B, 0x12));
            Span<PointF> seeds = stackalloc PointF[4]
            {
                new(at.X - 3f, at.Y - 6f), new(at.X + 1f, at.Y - 9f),
                new(at.X - 6f, at.Y - 10f), new(at.X + 4f, at.Y - 5f),
            };
            foreach (PointF s in seeds)
            {
                g.FillEllipse(seedBrush, s.X - 1f, s.Y - 1.3f, 2f, 2.6f);
            }
        }

        private void DrawPizzaSlice(Graphics g, PointF at)
        {
            var apex = at;
            var edge1 = new PointF(at.X - 8f, at.Y - 16f);
            var edge2 = new PointF(at.X + 9f, at.Y - 14f);

            Span<PointF> pts = stackalloc PointF[3] { apex, edge1, edge2 };
            using var path = new GraphicsPath();
            path.AddPolygon(pts.ToArray());
            using var cheeseBrush = new SolidBrush(Color.FromArgb(255, 0xF0, 0xB8, 0x4A));
            using var cheesePen = new Pen(Color.FromArgb(255, 0xB5, 0x7A, 0x1E), 1f);
            g.FillPath(cheeseBrush, path);
            g.DrawPath(cheesePen, path);

            using var crustPen = new Pen(Color.FromArgb(255, 0xD9, 0x9A, 0x50), 3.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(crustPen, edge1, edge2);

            using var pepBrush = new SolidBrush(Color.FromArgb(255, 0xB5, 0x35, 0x2C));
            Span<PointF> pepperoni = stackalloc PointF[3]
            {
                new(at.X - 2f, at.Y - 7f), new(at.X + 3f, at.Y - 10f), new(at.X - 5f, at.Y - 11f),
            };
            foreach (PointF p in pepperoni)
            {
                g.FillEllipse(pepBrush, p.X - 1.4f, p.Y - 1.4f, 2.8f, 2.8f);
            }
        }

        /// Stands still, one arm flinging outward and down on a repeating
        /// cycle while a trailing stream of dollar bills flies out from the
        /// hand and arcs down and away -- a "make it rain" gesture.
        private void DrawThrowMoney(Graphics g, double activityPhase)
        {
            DrawTorso(g, ShoulderL, ShoulderR, HipL, HipR);

            var footL = new PointF(HipL.X, (float)GroundY);
            var footR = new PointF(HipR.X, (float)GroundY);
            DrawLimb(g, HipL, footL, 0, LimbKind.Leg);
            DrawLimb(g, HipR, footR, 0, LimbKind.Leg);

            DrawSwingArm(g, ShoulderL, 0.15, mirror: -1, armLen: 34, elbowBend: 4f);

            double throwAngle = 0.95 + 0.85 * Math.Sin(activityPhase * 2.2);
            PointF hand = SwingHandPos(ShoulderR, throwAngle, mirror: 1, armLen: 34);
            DrawLimb(g, ShoulderR, hand, -6f, LimbKind.Arm);

            DrawDollarBills(g, hand, activityPhase);
        }

        private void DrawDollarBills(Graphics g, PointF hand, double activityPhase)
        {
            const int Count = 4;
            for (int k = 0; k < Count; k++)
            {
                double t = Mod(activityPhase * 1.3 - k * (2 * Math.PI / Count), 2 * Math.PI);
                double p = t / (2 * Math.PI); // 0 = just thrown, 1 = about to loop
                if (p > 0.92) continue;

                float dist = (float)(p * 46);
                float fall = (float)(p * p * 30);
                var billAt = new PointF(hand.X + dist, hand.Y - dist * 0.3f + fall);
                float rotation = (float)(p * 260 - 30 + k * 35);
                int alpha = (int)(255 * Math.Min(1, (1 - p) * 1.6));
                DrawDollarBill(g, billAt, rotation, alpha);
            }
        }

        private static void DrawDollarBill(Graphics g, PointF at, float rotationDeg, int alpha)
        {
            const float w = 13f, h = 7f;
            using var billBrush = new SolidBrush(Color.FromArgb(alpha, 0x3B, 0x8F, 0x4A));
            using var billPen = new Pen(Color.FromArgb(alpha, 0x1F, 0x5C, 0x2A), 0.7f);
            using var markPen = new Pen(Color.FromArgb(alpha, 255, 255, 255), 0.8f);

            GraphicsState state = g.Save();
            g.TranslateTransform(at.X, at.Y);
            g.RotateTransform(rotationDeg);
            var rect = new RectangleF(-w / 2, -h / 2, w, h);
            g.FillRectangle(billBrush, rect);
            g.DrawRectangle(billPen, rect.X, rect.Y, rect.Width, rect.Height);
            g.DrawEllipse(markPen, -1.6f, -1.6f, 3.2f, 3.2f);
            g.Restore(state);
        }

        private static double Mod(double a, double m)
        {
            double r = a % m;
            return r < 0 ? r + m : r;
        }

        /// Straight-ish arm swing used by the non-gait idle vignettes: the
        /// hand sweeps on a fixed-radius arc from the shoulder, where
        /// angleFromDown=0 hangs straight down, pi/2 points out to the side,
        /// and pi points straight up overhead. `mirror` picks which side the
        /// arm swings out to (-1 left, +1 right).
        private void DrawSwingArm(Graphics g, PointF shoulder, double angleFromDown, float mirror, float armLen, float elbowBend)
        {
            PointF hand = SwingHandPos(shoulder, angleFromDown, mirror, armLen);
            DrawLimb(g, shoulder, hand, elbowBend, LimbKind.Arm);
        }

        private static PointF SwingHandPos(PointF shoulder, double angleFromDown, float mirror, float armLen)
        {
            return new PointF(
                (float)(shoulder.X + mirror * armLen * Math.Sin(angleFromDown)),
                (float)(shoulder.Y + armLen * Math.Cos(angleFromDown)));
        }

        private void DrawDumbbell(Graphics g, PointF hand)
        {
            const float barHalf = 8f, plateR = 5f;
            g.DrawLine(_dumbbellBarPen, hand.X - barHalf, hand.Y, hand.X + barHalf, hand.Y);
            g.FillEllipse(_dumbbellPlateBrush, hand.X - barHalf - plateR, hand.Y - plateR, plateR * 2, plateR * 2);
            g.FillEllipse(_dumbbellPlateBrush, hand.X + barHalf - plateR, hand.Y - plateR, plateR * 2, plateR * 2);
        }

        /// A soft-cornered shape across six points -- shoulders, a slight
        /// waist inset, and hips -- standing in for the shirt/torso so limbs
        /// read as attached to a tapered body instead of a flat-sided slab.
        /// Callers pass the actual shoulder/hip points (already shifted for
        /// lean/squat) so the shape stays rigid.
        private void DrawTorso(Graphics g, PointF shoulderL, PointF shoulderR, PointF hipL, PointF hipR)
        {
            var waistL = new PointF(WaistL.X, shoulderL.Y + (hipL.Y - shoulderL.Y) * 0.55f);
            var waistR = new PointF(WaistR.X, shoulderR.Y + (hipR.Y - shoulderR.Y) * 0.55f);

            Span<PointF> pts = stackalloc PointF[6] { shoulderL, waistL, hipL, hipR, waistR, shoulderR };
            using var path = new GraphicsPath();
            path.AddClosedCurve(pts.ToArray(), 0.2f);
            g.FillPath(_shirtBrush, path);
            g.DrawPath(_shirtPen, path);
        }

        /// A filled trapezoid from `a` (radius rA) to `b` (radius rB), giving
        /// a limb segment that tapers along its length instead of a
        /// uniform-width stick.
        private void DrawTaperedSegment(Graphics g, PointF a, PointF b, float rA, float rB, SolidBrush fill, Pen outline)
        {
            float dx = b.X - a.X, dy = b.Y - a.Y;
            float len = (float)Math.Sqrt(dx * dx + dy * dy);
            if (len < 0.5f) return;
            float ux = dx / len, uy = dy / len;
            float px = -uy, py = ux;

            var a1 = new PointF(a.X + px * rA, a.Y + py * rA);
            var a2 = new PointF(a.X - px * rA, a.Y - py * rA);
            var b1 = new PointF(b.X + px * rB, b.Y + py * rB);
            var b2 = new PointF(b.X - px * rB, b.Y - py * rB);

            Span<PointF> pts = stackalloc PointF[4] { a1, b1, b2, a2 };
            using var path = new GraphicsPath();
            path.AddClosedCurve(pts.ToArray(), 0.08f);
            g.FillPath(fill, path);
            g.DrawPath(outline, path);
        }

        /// A simple rounded hand, oriented along the forearm so it reads as
        /// an oval palm rather than a plain dot.
        private void DrawHand(Graphics g, PointF at, PointF from)
        {
            float dx = at.X - from.X, dy = at.Y - from.Y;
            double angleDeg = Math.Atan2(dy, dx) * 180 / Math.PI;

            GraphicsState state = g.Save();
            g.TranslateTransform(at.X, at.Y);
            g.RotateTransform((float)angleDeg);
            const float w = 10f, h = 6.6f;
            var rect = new RectangleF(-w * 0.3f, -h / 2, w, h);
            g.FillEllipse(_skinBrush, rect);
            g.DrawEllipse(_handOutlinePen, rect);
            g.Restore(state);
        }

        /// A simple sneaker at a fixed forward-pointing orientation
        /// (independent of the shin's current angle, like a real ankle
        /// stays roughly flat), with a rounded toe, a defined heel and a
        /// dark sole band -- sized up so it reads as a shoe rather than a
        /// stick poking out from the ankle.
        private void DrawSneaker(Graphics g, PointF ankle)
        {
            const float ToeLen = 18f, HeelLen = 7f, Height = 11f;
            PointF P(float x, float y) => new(ankle.X + x, ankle.Y + y);

            Span<PointF> pts = stackalloc PointF[6]
            {
                P(-HeelLen * 0.4f, -Height * 0.55f),  // top of heel/ankle cuff
                P(-HeelLen, Height * 0.25f),           // back of heel
                P(-HeelLen * 0.7f, Height * 0.68f),    // sole back corner
                P(ToeLen * 0.85f, Height * 0.68f),     // sole front corner
                P(ToeLen, Height * 0.05f),             // toe tip
                P(ToeLen * 0.3f, -Height * 0.5f),      // top of instep
            };
            using var path = new GraphicsPath();
            path.AddClosedCurve(pts.ToArray(), 0.35f);
            g.FillPath(_shoeBrush, path);
            g.DrawPath(_shoePen, path);

            Span<PointF> sole = stackalloc PointF[4]
            {
                P(-HeelLen * 0.85f, Height * 0.55f),
                P(ToeLen * 0.95f, Height * 0.55f),
                P(ToeLen * 0.8f, Height * 0.85f),
                P(-HeelLen * 0.6f, Height * 0.85f),
            };
            using var solePath = new GraphicsPath();
            solePath.AddClosedCurve(sole.ToArray(), 0.3f);
            g.FillPath(_soleBrush, solePath);
        }

        /// Draws a two-segment limb (anchor -> joint -> end) where the joint
        /// is offset perpendicular to the anchor-end line by `bendOut`
        /// pixels, giving an elbow/knee bend instead of a straight stick.
        private void DrawLimb(Graphics g, PointF anchor, PointF end, float bendOut, LimbKind kind, float bendAlong = 0.5f)
        {
            PointF joint = BentJoint(anchor, end, bendOut, bendAlong);
            DrawLimbSegments(g, anchor, joint, end, kind);
        }

        private void DrawLimbSegments(Graphics g, PointF anchor, PointF joint, PointF end, LimbKind kind)
        {
            bool isArm = kind == LimbKind.Arm;
            SolidBrush fill = isArm ? _shirtBrush : _pantsBrush;
            Pen outline = isArm ? _shirtPen : _pantsPen;
            float rAnchor = isArm ? 7.2f : 8.2f;
            float rJoint = isArm ? 5.6f : 6.4f;
            float rEnd = isArm ? 4.4f : 5.0f;

            DrawTaperedSegment(g, anchor, joint, rAnchor, rJoint, fill, outline);
            DrawTaperedSegment(g, joint, end, rJoint, rEnd, fill, outline);
            g.FillEllipse(fill, joint.X - rJoint, joint.Y - rJoint, rJoint * 2, rJoint * 2);
            g.DrawEllipse(outline, joint.X - rJoint, joint.Y - rJoint, rJoint * 2, rJoint * 2);

            if (isArm)
            {
                DrawHand(g, end, anchor);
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

        public void Dispose()
        {
            _headSprite.Dispose();
            _shirtBrush.Dispose();
            _shirtPen.Dispose();
            _pantsBrush.Dispose();
            _pantsPen.Dispose();
            _shoeBrush.Dispose();
            _shoePen.Dispose();
            _soleBrush.Dispose();
            _skinBrush.Dispose();
            _handOutlinePen.Dispose();
            _dumbbellBarPen.Dispose();
            _dumbbellPlateBrush.Dispose();
        }
    }
}
