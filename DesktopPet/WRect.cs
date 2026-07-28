namespace DesktopPet
{
    /// Minimal rectangle type so the simulation code doesn't need to pull in
    /// WPF's System.Windows.Rect (this project intentionally has no WPF
    /// dependency -- see the README for why).
    internal readonly struct WRect
    {
        public double Left { get; }
        public double Top { get; }
        public double Right { get; }
        public double Bottom { get; }

        public double Width => Right - Left;
        public double Height => Bottom - Top;
        public bool IsEmpty => Right <= Left || Bottom <= Top;

        public WRect(double left, double top, double right, double bottom)
        {
            Left = left;
            Top = top;
            Right = right;
            Bottom = bottom;
        }

        public static WRect Intersect(WRect a, WRect b)
        {
            double left = System.Math.Max(a.Left, b.Left);
            double top = System.Math.Max(a.Top, b.Top);
            double right = System.Math.Min(a.Right, b.Right);
            double bottom = System.Math.Min(a.Bottom, b.Bottom);
            return new WRect(left, top, right, bottom);
        }
    }
}
