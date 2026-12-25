using Avalonia;
using Avalonia.Controls;

namespace TwitchLeecher.Gui.Controls
{
    // Places each child by its Start/End (seconds) on a timeline of Duration seconds, in line with a RangeStrip of the same width.
    public class TimelinePanel : Panel
    {
        private const double Gap = 2;
        // keeps a very short part visible
        private const double MinWidthOfPart = 3;

        public static readonly StyledProperty<double> DurationProperty =
            AvaloniaProperty.Register<TimelinePanel, double>(nameof(Duration));

        public static readonly AttachedProperty<double> StartProperty =
            AvaloniaProperty.RegisterAttached<TimelinePanel, Control, double>("Start");

        public static readonly AttachedProperty<double> EndProperty =
            AvaloniaProperty.RegisterAttached<TimelinePanel, Control, double>("End");

        static TimelinePanel()
        {
            AffectsMeasure<TimelinePanel>(DurationProperty);
            AffectsParentMeasure<TimelinePanel>(StartProperty, EndProperty);
        }

        public double Duration
        {
            get => GetValue(DurationProperty);
            set => SetValue(DurationProperty, value);
        }

        public static double GetStart(Control control) => control.GetValue(StartProperty);
        public static void SetStart(Control control, double value) => control.SetValue(StartProperty, value);
        public static double GetEnd(Control control) => control.GetValue(EndProperty);
        public static void SetEnd(Control control, double value) => control.SetValue(EndProperty, value);

        private Rect PartBounds(Control child, Size size)
        {
            if (Duration <= 0)
            {
                return default;
            }

            double left = GetStart(child) / Duration * size.Width;
            double right = GetEnd(child) / Duration * size.Width;
            return new Rect(left, 0, Math.Max(MinWidthOfPart, right - left - Gap), size.Height);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            double height = 0;

            foreach (Control child in Children)
            {
                child.Measure(PartBounds(child, availableSize).Size);
                height = Math.Max(height, child.DesiredSize.Height);
            }

            return new Size(0, height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            foreach (Control child in Children)
            {
                child.Arrange(PartBounds(child, finalSize));
            }

            return finalSize;
        }
    }
}
