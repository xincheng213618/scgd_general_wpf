using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Spectrum;

internal partial class FilterWheelPicker : UserControl
{
    public static readonly DependencyProperty PositionsProperty = DependencyProperty.Register(
        nameof(Positions), typeof(IEnumerable<KeyValuePair<int, string>>), typeof(FilterWheelPicker),
        new PropertyMetadata(null, (d, _) => ((FilterWheelPicker)d).BuildRotor()));

    public static readonly DependencyProperty CurrentPositionProperty = DependencyProperty.Register(
        nameof(CurrentPosition), typeof(int), typeof(FilterWheelPicker),
        new PropertyMetadata(-1, (d, e) => ((FilterWheelPicker)d).PositionChanged((int)e.OldValue)));

    public static readonly DependencyProperty MovingToProperty = DependencyProperty.Register(
        nameof(MovingTo), typeof(int), typeof(FilterWheelPicker),
        new PropertyMetadata(-1, (d, _) => ((FilterWheelPicker)d).Align(true)));

    public int MovingTo
    {
        get => (int)GetValue(MovingToProperty);
        set => SetValue(MovingToProperty, value);
    }

    public IEnumerable<KeyValuePair<int, string>>? Positions
    {
        get => (IEnumerable<KeyValuePair<int, string>>?)GetValue(PositionsProperty);
        set => SetValue(PositionsProperty, value);
    }

    public int CurrentPosition
    {
        get => (int)GetValue(CurrentPositionProperty);
        set => SetValue(CurrentPositionProperty, value);
    }

    internal int TargetPosition
    {
        get => Targets.SelectedValue is int position ? position : -1;
        set => Targets.SelectedValue = value < 0 ? null : value;
    }

    private readonly RotateTransform counterRotation = new();
    private readonly List<Button> lenses = [];
    private KeyValuePair<int, string>[] positions = [];

    public FilterWheelPicker() => InitializeComponent();

    private void BuildRotor()
    {
        var updated = Positions?.ToArray() ?? [];
        if (updated.SequenceEqual(positions)) return;
        positions = updated;
        foreach (Button lens in lenses) Rotor.Children.Remove(lens);
        lenses.Clear();
        Targets.ItemsSource = positions;
        // At radius 66, neighboring centers on a 12-port wheel are just over 34 units apart.
        bool compact = positions.Length > 6;
        double diameter = compact ? 32 : 50;
        double radius = compact ? 66 : 60;
        double origin = 100 - diameter / 2;
        for (int slot = 0; slot < positions.Length; slot++)
        {
            var (index, label) = positions[slot];
            double angle = Math.Tau * slot / positions.Length;
            var lens = new Button
            {
                Style = (Style)Resources["Lens"],
                Width = diameter, Height = diameter,
                Content = index.ToString(),
                ToolTip = label,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = counterRotation
            };
            AutomationProperties.SetName(lens, label);
            Canvas.SetLeft(lens, origin + radius * Math.Sin(angle));
            Canvas.SetTop(lens, origin - radius * Math.Cos(angle));
            lens.Click += (_, _) => TargetPosition = index;
            lenses.Add(lens);
            Rotor.Children.Add(lens);
        }
        TargetPosition = CurrentPosition;
        Align(false);
    }

    private void DialVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => Align(false);

    private void PositionChanged(int previous)
    {
        // Follow a readback unless the operator has picked another destination.
        if (TargetPosition == previous || TargetPosition < 0)
            TargetPosition = CurrentPosition;
        if (MovingTo < 0) Align(previous >= 0);
    }

    private void TargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WheelList.IsVisible && Targets.SelectedItem is { } selected) WheelList.ScrollIntoView(selected);
        UpdateRings();
        CommandManager.InvalidateRequerySuggested();
    }

    private void UpdateRings()
    {
        int target = MovingTo >= 0 ? MovingTo : TargetPosition;
        for (int i = 0; i < lenses.Count; i++)
            lenses[i].BorderBrush = MovingTo < 0 && positions[i].Key == CurrentPosition ? Brushes.Turquoise
                : positions[i].Key == target ? Brushes.Gold : Brushes.Transparent;
    }

    private void Align(bool animate)
    {
        UpdateRings();
        bool moving = MovingTo >= 0;
        int position = moving ? MovingTo : CurrentPosition;
        int slot = Array.FindIndex(positions, p => p.Key == position);
        IndexMark.Visibility = !moving && slot >= 0 ? Visibility.Visible : Visibility.Hidden;

        // Start from the live angle even on a rapid reply. Stop short until the device confirms.
        double from = Rotation.Angle;
        double arc = slot < 0 ? 0 : Math.IEEERemainder(-360d * slot / positions.Length - from, 360);
        double to = from + arc * (moving ? 0.8 : 1);
        bool move = animate && Dial.IsVisible && Math.Abs(arc) > 0.01;
        var duration = TimeSpan.FromMilliseconds(Math.Clamp(260 + 4.5 * Math.Abs(arc), 360, 850));
        Turn(Rotation, from, to);
        Turn(counterRotation, -from, -to);

        void Turn(RotateTransform transform, double start, double end)
        {
            transform.Angle = end;
            transform.BeginAnimation(RotateTransform.AngleProperty, move ? new DoubleAnimation(start, end, duration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
                FillBehavior = FillBehavior.Stop
            } : null);
        }
    }
}
