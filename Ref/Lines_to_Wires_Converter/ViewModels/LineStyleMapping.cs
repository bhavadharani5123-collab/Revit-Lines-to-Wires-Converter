using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace Lines_to_Wires_Converter.ViewModels
{
    /// <summary>
    ///     Represents a single row in the Line Style → Wire Type mapping table
    /// </summary>
    public class LineStyleMapping : INotifyPropertyChanged
    {
        private string _selectedWireType = string.Empty;

        /// <summary>Display name of the line style (e.g. "BLACK", "BLUE - GI Conduit For Lighting")</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>Brush used to draw the line preview swatch</summary>
        public SolidColorBrush LineColor { get; set; } = Brushes.Black;

        /// <summary>True for dashed/dotted line styles</summary>
        public bool IsDashed { get; set; }

        /// <summary>Number of detail lines with this style in the view</summary>
        public int LineCount { get; set; }


        /// <summary>Currently selected wire type for this line style</summary>
        public string SelectedWireType
        {
            get => _selectedWireType;
            set
            {
                if (_selectedWireType == value) return;
                _selectedWireType = value;
                OnPropertyChanged();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
