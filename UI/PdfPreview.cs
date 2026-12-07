using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PdfSharp.Pdf.IO;
using PdfiumViewer;

namespace TPL
{
	// The editor cache owns the document and first page. Further rasters belong to the renderer.
	internal sealed class PdfPreview : IDisposable
	{
		private static readonly SemaphoreSlim PdfiumGate = new(1, 1);
		private bool _disposed;

		internal PdfDocument Document { get; }
		internal PdfPageRaster FirstPage { get; }
		internal long SizeInBytes { get; }

		private PdfPreview(PdfDocument document, PdfPageRaster firstPage, long pdfBytes)
		{
			Document = document;
			FirstPage = firstPage;
			SizeInBytes = pdfBytes + (firstPage?.PixelCount ?? 0) * 4L;
		}

		internal static Task<PdfPreview> LoadAsync(string sourceFile, int pageIndex, int rotation, int viewportHeight,
			CancellationToken cancellationToken)
		{
			return RunPdfiumAsync(() => Load(sourceFile, pageIndex, rotation, viewportHeight, cancellationToken), cancellationToken);
		}

		private static PdfPreview Load(string sourceFile, int pageIndex, int rotation, int viewportHeight,
			CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			byte[] data;
			// Closing the editor can remove a temporary plot while the preview is being read.
			using (var input = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
			{
				data = rotation == 0 && pageIndex == -1
					? ReadPdf(input, cancellationToken)
					: BuildPreviewData(input, pageIndex, rotation, cancellationToken);
			}

			cancellationToken.ThrowIfCancellationRequested();
			var stream = new MemoryStream(data, writable: false);
			PdfDocument document = null;
			PdfPageRaster firstPage = null;
			try
			{
				document = PdfDocument.Load(stream);
				if (document.PageCount == 0) throw new InvalidDataException("The PDF contains no pages.");
				cancellationToken.ThrowIfCancellationRequested();
				SizeF size = document.PageSizes[0];
				int height = viewportHeight > 0 ? Math.Max(480, viewportHeight) : 900;
				Size rasterSize = PdfPageRaster.GetSize(new SizeF(height * (size.Width / size.Height), height), detailed: false);
				try
				{
					firstPage = PdfPageRaster.Render(document, 0, rasterSize, null, cancellationToken);
				}
				catch (Exception ex) when (!(ex is OperationCanceledException))
				{
					Trace.WriteLine($"[PdfEditor] Prepare first page '{sourceFile}': {ex}");
				}
				cancellationToken.ThrowIfCancellationRequested();
				return new PdfPreview(document, firstPage, data.LongLength);
			}
			catch
			{
				firstPage?.Dispose();
				if (document != null) document.Dispose(); // PDFium owns the stream after Load succeeds.
				else stream.Dispose();
				throw;
			}
		}

		internal Task<PdfPageRaster> RenderAsync(int page, Size size,
			IReadOnlyList<(RectangleF Area, PdfPageLink Link)> knownLinks, CancellationToken cancellationToken)
		{
			return RunPdfiumAsync(() => PdfPageRaster.Render(Document, page, size, knownLinks, cancellationToken), cancellationToken);
		}

		// PDFium's native calls have a shared lock. Waiting and releasing documents on the
		// worker keeps that lock out of paint, input, and window teardown.
		private static async Task<T> RunPdfiumAsync<T>(Func<T> work, CancellationToken cancellationToken)
		{
			await PdfiumGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				return await Task.Run(work, cancellationToken).ConfigureAwait(false);
			}
			finally
			{
				PdfiumGate.Release();
			}
		}

		private static byte[] ReadPdf(Stream input, CancellationToken cancellationToken)
		{
			var data = new byte[checked((int)input.Length)];
			int offset = 0;
			while (offset < data.Length)
			{
				cancellationToken.ThrowIfCancellationRequested();
				int read = input.Read(data, offset, Math.Min(65536, data.Length - offset));
				if (read == 0) throw new EndOfStreamException("The PDF ended before its expected length.");
				offset += read;
			}
			return data;
		}

		private static byte[] BuildPreviewData(Stream input, int pageIndex, int rotation, CancellationToken cancellationToken)
		{
			using var source = PdfReader.Open(input, PdfDocumentOpenMode.Import);
			using var preview = new PdfSharp.Pdf.PdfDocument();
			int first = pageIndex == -1 ? 0 : pageIndex;
			int end = pageIndex == -1 ? source.PageCount : pageIndex + 1;
			for (int i = first; i < end; i++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var page = preview.AddPage(source.Pages[i]);
				if (rotation != 0) page.Rotate = (page.Rotate + rotation) % 360;
			}
			using var output = new MemoryStream();
			preview.Save(output);
			return output.ToArray();
		}

		public void Dispose()
		{
			if (_disposed) return;
			_disposed = true;
			FirstPage?.Dispose();
			_ = DisposeDocumentAsync();
		}

		private async Task DisposeDocumentAsync()
		{
			try
			{
				await RunPdfiumAsync(() =>
				{
					Document.Dispose();
					return true;
				}, CancellationToken.None).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				Trace.WriteLine($"[PdfEditor] Dispose preview PDF: {ex}");
			}
		}
	}

	internal sealed class PdfPageRaster : IDisposable
	{
		internal Bitmap Image { get; }
		internal int PixelCount => Image.Width * Image.Height;
		internal IReadOnlyList<(RectangleF Area, PdfPageLink Link)> Links { get; }

		private PdfPageRaster(Bitmap image, IReadOnlyList<(RectangleF Area, PdfPageLink Link)> links)
		{
			Image = image;
			Links = links;
		}

		internal static Size GetSize(SizeF pageBounds, bool detailed)
		{
			if (!(pageBounds.Width > 0 && pageBounds.Height > 0)) return new Size(1, 1);
			double maxDimension = detailed ? 4096 : 1600;
			double maxPixels = detailed ? 5000000 : 1500000;
			double scale = Math.Min(1, Math.Min(maxDimension / Math.Max(pageBounds.Width, pageBounds.Height),
				Math.Sqrt(maxPixels / ((double)pageBounds.Width * pageBounds.Height))));
			return new Size(Math.Max(1, (int)(pageBounds.Width * scale)), Math.Max(1, (int)(pageBounds.Height * scale)));
		}

		internal static PdfPageRaster Render(PdfDocument document, int page, Size size,
			IReadOnlyList<(RectangleF Area, PdfPageLink Link)> knownLinks, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var image = (Bitmap)document.Render(page, size.Width, size.Height, 96, 96, PdfRenderFlags.Annotations);
			try
			{
				cancellationToken.ThrowIfCancellationRequested();
				return new PdfPageRaster(image, knownLinks ?? ReadLinks(document, page, size));
			}
			catch
			{
				image.Dispose();
				throw;
			}
		}

		private static IReadOnlyList<(RectangleF Area, PdfPageLink Link)> ReadLinks(PdfDocument document, int page, Size size)
		{
			try
			{
				var links = new List<(RectangleF Area, PdfPageLink Link)>();
				SizeF pageSize = document.PageSizes[page];
				foreach (PdfPageLink link in document.GetPageLinks(page, size).Links)
				{
					Rectangle bounds = document.RectangleFromPdf(page, link.Bounds);
					RectangleF normalized = RectangleF.FromLTRB(
						Math.Min(bounds.Left, bounds.Right) / pageSize.Width,
						Math.Min(bounds.Top, bounds.Bottom) / pageSize.Height,
						Math.Max(bounds.Left, bounds.Right) / pageSize.Width,
						Math.Max(bounds.Top, bounds.Bottom) / pageSize.Height);
					links.Add((normalized, link));
				}
				return links;
			}
			catch (Exception ex)
			{
				Trace.WriteLine($"[PdfEditor] Read links on page {page + 1}: {ex}");
				return Array.Empty<(RectangleF, PdfPageLink)>();
			}
		}

		public void Dispose()
		{
			Image.Dispose();
		}
	}
}
