using System.Windows.Interop;
using Autodesk.Revit.Attributes;
using Nice3point.Revit.Toolkit.External;
using Lines_to_Wires_Converter.Views;
using Lines_to_Wires_Converter.ViewModels;

namespace Lines_to_Wires_Converter.Commands
{
    /// <summary>
    ///     External command entry point — launches the Detail Lines to Wire dialog
    /// </summary>
    [UsedImplicitly]
    [Transaction(TransactionMode.Manual)]
    public class StartupCommand : ExternalCommand
    {
        public override void Execute()
        {
            var uiDoc = Application.ActiveUIDocument;
            if (uiDoc == null) return;

            var doc = uiDoc.Document;
            var activeView = uiDoc.ActiveView;

            var viewModel = new MainViewModel(doc, activeView);
            viewModel.AnalyzeView();

            var window = new MainWindow(viewModel);
            var helper = new WindowInteropHelper(window)
            {
                Owner = Application.MainWindowHandle
            };
            window.ShowDialog();
        }
    }
}