using System.Collections.Generic;
using System.IO;

namespace ColorVision.ImageEditor.Layers
{
    public enum ImageLayerKind
    {
        Composite,
        Channel,
        Derived,
    }

    public sealed record class ImageLayerDescriptor
    {
        public required string Id { get; init; }

        public required string DisplayName { get; init; }

        /// <summary>Identifies the source even while a different channel is selected.</summary>
        public string? SourceDescription { get; init; }

        public ImageLayerKind Kind { get; init; }

        /// <summary>Whether manually selecting this layer changes the preferred mode for the next image.</summary>
        public bool RememberOnImageChange { get; init; }

        public int? SourceChannelIndex { get; init; }

        public static string? GetFileFormatLabel(string? filePath) => Path.GetExtension(filePath)?.ToUpperInvariant() switch
        {
            ".TIFF" => "TIF",
            ".JPEG" => "JPG",
            { Length: > 1 } extension => extension[1..],
            _ => null,
        };
    }

    public interface IImageLayerController
    {
        IReadOnlyList<ImageLayerDescriptor> Layers { get; }

        ImageLayerDescriptor? DefaultLayer { get; }

        void SelectLayer(ImageLayerDescriptor layer);
    }
}
