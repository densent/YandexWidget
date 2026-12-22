using Microsoft.Extensions.DependencyInjection;

namespace YandexWidget;

public partial class App : Application
{
    private readonly IServiceProvider _services;

    public App(IServiceProvider services)
    {
        InitializeComponent();
        _services = services;
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        // The real size and position are managed by TaskbarWindowController
        // (physical pixels of the taskbar's free area).
        return new Window(_services.GetRequiredService<MainPage>())
        {
            Title = "Яндекс Музыка — виджет",
            Width = 496,
            Height = 48,
        };
    }
}
