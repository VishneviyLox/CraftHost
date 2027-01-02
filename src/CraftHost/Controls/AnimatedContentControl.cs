using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CraftHost.Controls;

/// <summary>Мягкое появление страницы при навигации — без задержек и блокировки ввода.</summary>
public sealed class AnimatedContentControl : ContentControl
{
    protected override void OnContentChanged(object oldContent, object newContent)
    {
        base.OnContentChanged(oldContent, newContent);
        if (newContent == null) return;
        var transform = new TranslateTransform(0, 0);
        RenderTransform = transform;
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = easing });
        transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(9, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = easing });
    }
}
