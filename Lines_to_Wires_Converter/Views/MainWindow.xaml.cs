using System.Windows;
using Lines_to_Wires_Converter.ViewModels;

namespace Lines_to_Wires_Converter.Views
{
    /// <summary>
    ///     Code-behind for the Detail Lines to Wire dialog
    /// </summary>
    public partial class MainWindow : Window
    {
        public MainWindow() : this(new MainViewModel())
        {
        }

        public MainWindow(MainViewModel viewModel)
        {
            InitializeComponent();
            viewModel.RequestClose += () => Close();
            DataContext = viewModel;
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
