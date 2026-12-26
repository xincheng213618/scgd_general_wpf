using ColorVision.Themes;
using System;
using System.Collections.Generic;
using System.Windows;

namespace ColorVision.Engine.Services.Devices.Algorithm
{
    public partial class DisplayAlgorithmWindow : Window
    {
        public DisplayAlgorithmWindow(DisplayAlgorithmMeta meta, IEnumerable<DeviceAlgorithm> devices, string? imageFilePath)
        {
            ArgumentNullException.ThrowIfNull(meta);
            InitializeComponent();
            Title = meta.DisplayName;
            var editor = new DisplayAlgorithmEditor(meta, devices, imageFilePath) { Margin = new Thickness(10) };
            Content = editor;
            Closed += (_, _) => editor.Dispose();
        }

        private void Window_Initialized(object sender, EventArgs e) => this.ApplyCaption();
    }
}
