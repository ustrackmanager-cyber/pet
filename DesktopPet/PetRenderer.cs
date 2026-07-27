using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;

namespace DesktopPet
{
    /// Renders one frame of the pet into an ARGB bitmap: the user's cropped
    /// photo (head + neck + shoulders) plus four procedurally animated limbs
    /// that give it a simple crawling/climbing gait. There's no full-body
    /// photo to draw from, so the limbs are plain rounded-capsule shapes
    /// colored to match the turtleneck rather than an attempt at
    /// photorealism.
    internal sealed class PetRenderer : IDisposable
    {
        public const int CanvasWidth = 220;
        public const int CanvasHeight = 232;

        private const float ImageDisplayWidth = 140;
        private const float ImageDisplayHeight = ImageDisplayWidth * 402f / 320f; // 176.4
        private const float ImageLeft = (CanvasWidth - ImageDisplayWidth) / 2f;
        private const float ImageTop = 6;

        private static readonly PointF ShoulderL = new(ImageLeft + 22, ImageTop + ImageDisplayHeight - 4);
        private static readonly PointF ShoulderR = new(ImageLeft + ImageDisplayWidth - 22, ImageTop + ImageDisplayHeight - 4);
        private static readonly PointF HipL = new(ImageLeft + 38, ImageTop + ImageDisplayHeight + 2);
        private static readonly PointF HipR = new(ImageLeft + ImageDisplayWidth - 38, ImageTop + ImageDisplayHeight + 2);

        /// Y (canvas-local) where hands/feet touch the surface the pet is
        /// standing on. Also doubles as the pet's approximate standing
        /// height when checking whether a window blocks its path.
        public const double GroundY = ImageTop + ImageDisplayHeight + 46;

        private const float Stride = 20;
        private const float Lift = 13;

        private static readonly Color LimbColor = Color.FromArgb(255, 0xF3, 0xF2, 0xEE);
        private static readonly Color LimbOutline = Color.FromArgb(255, 0xC9, 0xC7, 0xC0);

        private readonly Bitmap _headSprite;
        private readonly Pen _limbPen = new(LimbColor, 11) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        private readonly SolidBrush _jointBrush = new(LimbColor);
        private readonly Pen _jointPen = new(LimbOutline, 0.75f);

        public PetRenderer()
        {
            _headSprite = LoadEmbeddedSprite();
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

        /// phase: radians, advances over time proportional to movement speed.
        /// gaitStrength: 0 = standing still (idle sway only), 1 = full crawl gait.
        /// Draws into `target`, which must be CanvasWidth x CanvasHeight.
        public void RenderFrame(Bitmap target, double phase, double gaitStrength, double tiltDegrees, bool facingRight)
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

            DrawLimb(g, HipL, phase + Math.PI, gaitStrength);
            DrawLimb(g, HipR, phase, gaitStrength);
            DrawLimb(g, ShoulderL, phase, gaitStrength);
            DrawLimb(g, ShoulderR, phase + Math.PI, gaitStrength);

            g.DrawImage(_headSprite, new RectangleF(ImageLeft, ImageTop, ImageDisplayWidth, ImageDisplayHeight));
        }

        private void DrawLimb(Graphics g, PointF anchor, double phase, double gaitStrength)
        {
            double sweep = Stride * Math.Cos(phase) * gaitStrength;
            double swing = Math.Max(0, Math.Sin(phase)) * Lift * gaitStrength;
            float endX = (float)(anchor.X + sweep);
            float endY = (float)(GroundY - swing);

            g.DrawLine(_limbPen, anchor.X, anchor.Y, endX, endY);
            const float jr = 6.5f;
            g.FillEllipse(_jointBrush, endX - jr, endY - jr, jr * 2, jr * 2);
            g.DrawEllipse(_jointPen, endX - jr, endY - jr, jr * 2, jr * 2);
        }

        public void Dispose()
        {
            _headSprite.Dispose();
            _limbPen.Dispose();
            _jointBrush.Dispose();
            _jointPen.Dispose();
        }
    }
}
