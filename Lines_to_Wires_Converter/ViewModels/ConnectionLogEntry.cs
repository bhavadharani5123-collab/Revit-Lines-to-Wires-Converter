using System;
using System.Windows.Media;
using Autodesk.Revit.DB;

namespace Lines_to_Wires_Converter.ViewModels
{
    /// <summary>
    /// Represents an individual wire endpoint scan and connection log entry in the UI.
    /// </summary>
    public class ConnectionLogEntry
    {
        public string WireId { get; set; } = string.Empty;
        public ElementId? WireElementId { get; set; }
        public string Endpoint { get; set; } = "Start";
        public XYZ? WirePoint { get; set; }

        public string TargetElement { get; set; } = "None";
        public ElementId? TargetElementId { get; set; }
        public string Category { get; set; } = "-";
        public string ConnectorInfo { get; set; } = "-";

        public Connector? MatchedConnector { get; set; }
        public double DistanceFeet { get; set; }

        public string DistanceText => DistanceFeet > 0.001 ? $"{DistanceFeet:F1} ft" : "0.0 ft";
        public string AngleText { get; set; } = "N/A";
        public double Score { get; set; }

        public string Status { get; set; } = "Unconnected";
        public string Details { get; set; } = string.Empty;

        /// <summary>
        /// WPF Brush for the badge color in the Results DataGrid
        /// </summary>
        public Brush StatusBrush
        {
            get
            {
                return Status switch
                {
                    "Connected" => new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129)),       // Emerald green
                    "Already Connected" => new SolidColorBrush(System.Windows.Media.Color.FromRgb(99, 102, 241)),  // Indigo
                    "Matched" => new SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235)),            // Royal blue
                    "Ready" => new SolidColorBrush(System.Windows.Media.Color.FromRgb(14, 165, 233)),              // Sky blue
                    "Failed" => new SolidColorBrush(System.Windows.Media.Color.FromRgb(239, 68, 68)),             // Red
                    _ => new SolidColorBrush(System.Windows.Media.Color.FromRgb(107, 114, 128))                   // Cool Gray (Unconnected)
                };
            }
        }
    }
}
