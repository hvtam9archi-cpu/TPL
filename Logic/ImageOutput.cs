using System;
using System.IO;
using PdfiumViewer;

namespace TPL
{
	internal static class ImageOutput
	{
		internal static void SaveFirstPage(string pdfPath, string imagePath, int dpi, bool transparentBackground)
		{
			bool isPng = string.Equals(Path.GetExtension(imagePath), ".png", StringComparison.OrdinalIgnoreCase);
			using var document = PdfDocument.Load(pdfPath);
			var size = document.PageSizes[0];
			int width = Math.Max(1, (int)(size.Width * dpi / 72.0));
			int height = Math.Max(1, (int)(size.Height * dpi / 72.0));
			var flags = PdfRenderFlags.Annotations;
			if (isPng && transparentBackground) flags |= PdfRenderFlags.Transparent;
			using var image = document.Render(0, width, height, dpi, dpi, flags);
			image.Save(imagePath, isPng ? System.Drawing.Imaging.ImageFormat.Png : System.Drawing.Imaging.ImageFormat.Jpeg);
		}
	}
}
