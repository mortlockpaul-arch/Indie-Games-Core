using System.Windows;

namespace IndieGames.CatalogueMaintainer;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        MainWindow = new CatalogueWindow();
        MainWindow.Show();
    }
}
