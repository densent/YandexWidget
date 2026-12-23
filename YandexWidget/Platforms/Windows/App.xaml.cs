using Microsoft.UI.Xaml;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace YandexWidget.WinUI
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : MauiWinUIApplication
    {
        // Kept in a static field for the whole process lifetime. The widget
        // lives in the taskbar rather than in a normal window, so a second copy
        // would silently stack on top of the first one and add a duplicate tray
        // icon. Named Local\ mutexes are scoped to the current user session.
        private static Mutex? _instanceMutex;

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            _instanceMutex = new Mutex(initiallyOwned: true, @"Local\YandexWidget.TaskbarOverlay", out var createdNew);
            if (!createdNew)
            {
                _instanceMutex.Dispose();
                _instanceMutex = null;
                Environment.Exit(0);
                return;
            }

            this.InitializeComponent();
        }

        protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
    }

}
