using System;
using System.IO;
using System.Threading.Tasks;
using ArchivoEscolar.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ArchivoEscolar.Desktop
{
    public sealed partial class MainPage
    {
        private static string WelcomeFlagPath => Path.Combine(OrganizerConfig.AppDataDir, "bienvenida.txt");

        // Se llama una vez desde MainPage_Loaded. Solo muestra la bienvenida la primera vez.
        private async Task ShowWelcomeIfFirstRunAsync()
        {
            try
            {
                if (File.Exists(WelcomeFlagPath)) return;
                await ShowWelcomeAsync();
                Directory.CreateDirectory(OrganizerConfig.AppDataDir);
                File.WriteAllText(WelcomeFlagPath, DateTime.Now.ToString("s"));
            }
            catch (Exception ex) { AppLog.Write("No se pudo mostrar la bienvenida", ex); }
        }

        private async Task ShowWelcomeAsync()
        {
            bool hasFolder = !string.IsNullOrWhiteSpace(_memory.ActiveRootPath());

            var panel = new StackPanel { Spacing = 14 };
            void Add(string text, bool bold = false) => panel.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 20,
                TextWrapping = TextWrapping.Wrap,
                FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
            });

            Add("Esta aplicación ordena tus documentos escolares por ti. Todo ocurre en tu computadora: nada se envía a internet.");
            Add("Así funciona", true);
            Add("1. Elige tu carpeta de trabajo con el botón «Seleccionar o cambiar carpeta».");
            Add("2. Copia tus documentos a la carpeta «Por organizar».");
            Add("3. Pulsa «Analizar y revisar», corrige lo que quieras y guarda. Tus documentos quedan en la carpeta «Organizados».");
            Add("Si algo no te gusta, usa «Deshacer última organización»: todo vuelve a su lugar.");

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Te damos la bienvenida",
                Content = new ScrollViewer { Content = panel },
                CloseButtonText = "Entendido"
            };
            if (!hasFolder)
            {
                dialog.PrimaryButtonText = "Elegir mi carpeta";
                dialog.DefaultButton = ContentDialogButton.Primary;
            }

            var result = await dialog.ShowAsync();
            if (!hasFolder && result == ContentDialogResult.Primary)
                ChooseFolder_Click(this, new RoutedEventArgs());
        }
    }
}
