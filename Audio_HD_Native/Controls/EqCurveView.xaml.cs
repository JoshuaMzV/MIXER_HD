using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Audio_HD.Controls;

public partial class EqCurveView : UserControl
{
    public static readonly DependencyProperty CurvePointsProperty =
        DependencyProperty.Register(nameof(CurvePoints), typeof(PointCollection), typeof(EqCurveView), new PropertyMetadata(null));

    public EqCurveView() => InitializeComponent();

    public PointCollection? CurvePoints
    {
        get => (PointCollection?)GetValue(CurvePointsProperty);
        set => SetValue(CurvePointsProperty, value);
    }
}
