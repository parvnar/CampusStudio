namespace CampusLink.App;

public partial class App : Application
{
    public App() => InitializeComponent();

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var standard = Environment.GetCommandLineArgs().Any(arg => arg == "--standard");
        if (standard)
            return new Window(new StandardPage())
            {
                Title = "CampusLink", Width = 960, Height = 680,
                MinimumWidth = 440, MinimumHeight = 420
            };
        var (width, height) = CalculatorSize();
        return new Window(new NavigationPage(new CalculatorPage()))
        {
            Title = "Calculator", Y = 0, Width = width, Height = height,
            MinimumWidth = 350, MinimumHeight = 480
        };
    }

    internal static (double Width, double Height) CalculatorSize()
    {
        var display = DeviceDisplay.Current.MainDisplayInfo;
        return (Math.Clamp(display.Width / display.Density - 40, 350, 474),
            Math.Clamp(display.Height / display.Density - 80, 480, 796));
    }
}
