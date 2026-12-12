using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace ColorVision.Archive;

// The early windows used continuously running WPF clocks. Keep them local to the mounted print.
internal abstract class AnimatedFacsimile : Grid, IAnimatedPrint
{
    private readonly Storyboard _motion = new();
    private bool _requested;
    private bool _started;

    protected AnimatedFacsimile()
    {
        Timeline.SetDesiredFrameRate(_motion, 30);
        Loaded += (_, _) => UpdateMotion();
        IsVisibleChanged += (_, _) => UpdateMotion();
        Unloaded += (_, _) =>
        {
            if (_started) _motion.Remove(this);
            _started = false;
        };
    }

    protected void Animate(string target, DependencyProperty property, AnimationTimeline animation)
    {
        animation.RepeatBehavior = RepeatBehavior.Forever;
        Storyboard.SetTargetName(animation, target);
        Storyboard.SetTargetProperty(animation, new PropertyPath(property));
        _motion.Children.Add(animation);
    }

    public void TrackPointer(Point? point) { }

    public void SetAppearance(bool dark, bool moving)
    {
        _requested = moving;
        UpdateMotion();
    }

    private void UpdateMotion()
    {
        if (!_requested || !IsLoaded || !IsVisible)
        {
            if (_started) _motion.Pause(this);
        }
        else if (_started) _motion.Resume(this);
        else
        {
            _motion.Begin(this, isControllable: true);
            _started = true;
        }
    }
}
