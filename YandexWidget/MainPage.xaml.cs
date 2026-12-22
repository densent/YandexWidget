using YandexWidget.ViewModels;

namespace YandexWidget;

public partial class MainPage : ContentPage
{
    public MainPage(WidgetViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = viewModel;
    }
}
