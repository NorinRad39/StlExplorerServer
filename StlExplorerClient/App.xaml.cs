using Microsoft.Extensions.DependencyInjection;

namespace StlExplorerClient
{
    public partial class App : Application
    {
        public App()
        {
            InitializeComponent();
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            var window = new Window(new AppShell());

#if WINDOWS
            // Taille minimale ; la place de la fenêtre est gérée par GeometrieFenetre.
            window.MinimumWidth = 550;
            window.MinimumHeight = 600;
#endif

            return window;
        }
    }
}