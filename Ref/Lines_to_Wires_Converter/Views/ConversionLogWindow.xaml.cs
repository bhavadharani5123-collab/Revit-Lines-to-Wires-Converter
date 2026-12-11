using System;
using System.Windows;

namespace Lines_to_Wires_Converter.Views
{
    /// <summary>
    ///     Interaction logic for ConversionLogWindow.xaml
    /// </summary>
    public partial class ConversionLogWindow : Window
    {
        public ConversionLogWindow(string logText)
        {
            InitializeComponent();
            LogTextBox.Text = logText;
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(LogTextBox.Text);
                MessageBox.Show("Logs copied to clipboard!", "Success", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to copy logs: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
