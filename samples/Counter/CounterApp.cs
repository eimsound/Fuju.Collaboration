using Fuju;

namespace CounterSample;

/// <summary>The application.</summary>
[Main]
public sealed class CounterApp : App
{
    protected override Window MainWindow() =>
        new("Shared counter", new Size(560, 420), () => new CounterDemo()) { MinSize = new Size(420, 340) };
}
