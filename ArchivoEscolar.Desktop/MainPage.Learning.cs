using System;
using ArchivoEscolar.Core;
using Microsoft.UI.Xaml;

namespace ArchivoEscolar.Desktop
{
    public sealed partial class MainPage
    {
        // Botón "Olvidar lo aprendido" (se conecta desde MainPage.xaml con Click="ForgetLearned_Click").
        private async void ForgetLearned_Click(object sender, RoutedEventArgs e)
        {
            int n = Learned.Count;
            if (n == 0)
            {
                await ShowMessage("Aprendizaje", "Todavía no hay correcciones guardadas.");
                return;
            }
            if (!await Confirm("Olvidar lo aprendido",
                $"Se olvidarán {n} correcciones. Tus documentos no se tocan.", "Olvidar")) return;
            Learned.Clear();
        }
    }
}
