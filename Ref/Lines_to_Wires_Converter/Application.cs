using Lines_to_Wires_Converter.Commands;
using Nice3point.Revit.Extensions;
using Nice3point.Revit.Extensions.UI;
using Nice3point.Revit.Toolkit.External;

namespace Lines_to_Wires_Converter
{
    /// <summary>
    ///     Application entry point
    /// </summary>
    [UsedImplicitly]
    public class Application : ExternalApplication
    {
        public override void OnStartup()
        {
            CreateRibbon();
        }

        private void CreateRibbon()
        {
            var tabName = "Lines to Wires";
            Application.CreateRibbonTab(tabName);

            var panel = Application.CreatePanel("Commands", tabName);

            panel.AddPushButton<StartupCommand>("Execute")
                .SetImage("/Lines_to_Wires_Converter;component/Resources/Icons/RibbonIcon16.png")
                .SetLargeImage("/Lines_to_Wires_Converter;component/Resources/Icons/RibbonIcon32.png");
        }
    }
}