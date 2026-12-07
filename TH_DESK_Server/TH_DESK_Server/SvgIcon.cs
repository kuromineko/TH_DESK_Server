using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TH_DESK_Server
{
    /// <summary>
    /// Crisp 24x24 viewBox SVG path icon control that inherits Foreground automatically.
    /// </summary>
    public class SvgIcon : Control
    {
        public static readonly DependencyProperty DataProperty =
            DependencyProperty.Register(
                nameof(Data),
                typeof(Geometry),
                typeof(SvgIcon),
                new PropertyMetadata(null));

        public static readonly DependencyProperty IconSizeProperty =
            DependencyProperty.Register(
                nameof(IconSize),
                typeof(double),
                typeof(SvgIcon),
                new PropertyMetadata(16.0));

        public static readonly DependencyProperty StrokeWidthProperty =
            DependencyProperty.Register(
                nameof(StrokeWidth),
                typeof(double),
                typeof(SvgIcon),
                new PropertyMetadata(2.0));

        public static readonly DependencyProperty IsFilledProperty =
            DependencyProperty.Register(
                nameof(IsFilled),
                typeof(bool),
                typeof(SvgIcon),
                new PropertyMetadata(false));

        public Geometry? Data
        {
            get => (Geometry?)GetValue(DataProperty);
            set => SetValue(DataProperty, value);
        }

        public double IconSize
        {
            get => (double)GetValue(IconSizeProperty);
            set => SetValue(IconSizeProperty, value);
        }

        public double StrokeWidth
        {
            get => (double)GetValue(StrokeWidthProperty);
            set => SetValue(StrokeWidthProperty, value);
        }

        public bool IsFilled
        {
            get => (bool)GetValue(IsFilledProperty);
            set => SetValue(IsFilledProperty, value);
        }
    }
}
