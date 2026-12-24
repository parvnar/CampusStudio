namespace CampusLink.App;

public sealed class StandardPage : ContentPage
{
    private readonly WebView _view = new() { HorizontalOptions = LayoutOptions.Fill, VerticalOptions = LayoutOptions.Fill };

    public StandardPage()
    {
        Title = "CampusLink";
        Content = _view;
        Loaded += async (_, _) =>
        {
            try { _view.Source = await BackendLauncher.OpenUrlAsync("standard"); }
            catch (Exception ex) { Content = new Label { Text = ex.Message, Padding = 20 }; }
        };
    }
}
