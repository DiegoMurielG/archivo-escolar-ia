using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace ArchivoEscolar.Desktop
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        private Window? _window;

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            InitializeComponent();

            UnhandledException += (s, e) =>
            {
                ArchivoEscolar.Core.AppLog.Write("Error no controlado", e.Exception);
                e.Handled = true;
            };
            System.AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                ArchivoEscolar.Core.AppLog.Write("Error fatal", e.ExceptionObject as System.Exception);
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                ArchivoEscolar.Core.AppLog.Write("Error en segundo plano", e.Exception);
                e.SetObserved();
            };
        }

        /// <summary>
        /// Se ejecuta cuando inicia Archivo Escolar IA.
        /// </summary>
        protected override void OnLaunched(
            Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            // Crear la ventana principal
            _window = new MainWindow();

            // Mostrar nuestra interfaz
            _window.Content = new MainPage();

            // Activar la ventana
            _window.Activate();
        }
    }
}
