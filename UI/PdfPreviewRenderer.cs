using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Threading;
using PdfiumViewer;

namespace TPL
{
	internal sealed class PdfPreviewRenderer : PdfRenderer
	{
		private const int MaxCachedPixels = 12_000_000;
		private const int MaxCachedPages = 32;
		private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
		private readonly Dictionary<int, PdfPageRaster> _rasters = new();
		private readonly LinkedList<int> _rasterOrder = new();
		private readonly HashSet<int> _failedPages = new();
		private PdfPreview _preview;
		private CancellationTokenSource _renderCancellation;
		private int _renderingPage;
		private PdfPageLink _pressedLink;
		private Point _pressedLocation;
		private int _cachedPixels;
		private int _firstVisible;
		private int _lastVisible;
		private bool _prefetchForward = true;
		private bool _interactiveZoom;
		private bool _showPreview;

		internal bool IsInteractiveZoom => _interactiveZoom;

		internal void ShowPreview(PdfPreview preview)
		{
			if (_preview != preview)
			{
				_showPreview = false;
				_renderCancellation?.Cancel();
				ClearRasters();
				_preview = preview;
				_firstVisible = 0;
				_prefetchForward = true;
				_pressedLink = null;
				Load(preview.Document);
			}
			_showPreview = true;
			Invalidate();
		}

		internal void HidePreview()
		{
			_showPreview = false;
			_renderCancellation?.Cancel();
		}

		internal void BeginInteractiveZoom()
		{
			_interactiveZoom = true;
		}

		internal void EndInteractiveZoom()
		{
			if (!_interactiveZoom) return;
			_interactiveZoom = false;
			if (!IsDisposed) Invalidate();
		}

		protected override void OnPaint(PaintEventArgs e)
		{
			try
			{
				using var background = new SolidBrush(BackColor);
				e.Graphics.FillRectangle(background, e.ClipRectangle);
				if (!_showPreview || _preview == null) return;

				Rectangle viewport = ClientRectangle;
				int first = FindPageAtHeight(viewport.Top);
				if (first != _firstVisible) _prefetchForward = first > _firstVisible;
				_firstVisible = first;
				_lastVisible = first - 1;
				(int Page, Size Size)? missing = null;
				(int Page, Size Size)? detail = null;
				long largestMissingArea = 0;

				e.Graphics.InterpolationMode = InterpolationMode.Bilinear;
				e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
				for (int page = first; page < Document.PageCount; page++)
				{
					Rectangle bounds = GetPageClientBounds(page);
					if (bounds.Top >= viewport.Bottom) break;
					if (bounds.Bottom <= viewport.Top) continue;
					_lastVisible = page;
					Rectangle visibleBounds = Rectangle.Intersect(bounds, viewport);
					if (visibleBounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0) continue;

					PdfPageRaster raster = GetRaster(page);
					if (bounds.IntersectsWith(e.ClipRectangle)) PaintPage(e.Graphics, bounds, raster?.Image);
					if (_rasters.ContainsKey(page)) TouchRaster(page);
					if (_renderCancellation != null || _failedPages.Contains(page)) continue;

					if (raster == null)
					{
						long area = (long)visibleBounds.Width * visibleBounds.Height;
						if (area <= largestMissingArea) continue;
						largestMissingArea = area;
						missing = (page, PdfPageRaster.GetSize(bounds.Size, detailed: false));
					}
					else if (!_interactiveZoom && detail == null)
					{
						Size wanted = PdfPageRaster.GetSize(bounds.Size, detailed: true);
						if (raster.Image.Width + 2 < wanted.Width || raster.Image.Height + 2 < wanted.Height)
							detail = (page, wanted);
					}
				}

				if (_renderCancellation != null)
				{
					if (_renderingPage < _firstVisible - 1 || _renderingPage > _lastVisible + 1)
						_renderCancellation.Cancel();
					return;
				}
				if (_lastVisible < _firstVisible) return;
				var request = missing ?? detail;
				if (request == null && !_interactiveZoom)
				{
					// One page of lookahead in the scroll direction. Visible work always wins.
					int adjacent = _prefetchForward ? _lastVisible + 1 : _firstVisible - 1;
					if (adjacent >= 0 && adjacent < Document.PageCount && GetRaster(adjacent) == null &&
						!_failedPages.Contains(adjacent))
					{
						Size size = GetPageClientBounds(adjacent).Size;
						if (size.Width > 0 && size.Height > 0)
							request = (adjacent, PdfPageRaster.GetSize(size, detailed: false));
					}
				}

				if (request is { } next && MakeRasterRoom(next.Page, next.Size.Width * next.Size.Height))
				{
					var cancellation = new CancellationTokenSource();
					_renderCancellation = cancellation;
					_renderingPage = next.Page;
					_ = RenderPageAsync(_preview, next.Page, next.Size, GetRaster(next.Page)?.Links, cancellation);
				}
			}
			catch (Exception ex)
			{
				Trace.WriteLine($"[PdfEditor] Paint PDF preview: {ex}");
			}
		}

		private static void PaintPage(Graphics graphics, Rectangle bounds, Bitmap image)
		{
			if (image == null)
				graphics.FillRectangle(Brushes.White, bounds);
			else if (image.Size == bounds.Size)
				graphics.DrawImageUnscaled(image, bounds.Location);
			else
				graphics.DrawImage(image, bounds, 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
		}

		private async Task RenderPageAsync(PdfPreview preview, int page, Size size,
			IReadOnlyList<(RectangleF Area, PdfPageLink Link)> links, CancellationTokenSource cancellation)
		{
			PdfPageRaster raster = null;
			bool failed = false;
			try
			{
				try
				{
					raster = await preview.RenderAsync(page, size, links, cancellation.Token).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
				{
					// The PDF changed while this page was being prepared.
				}
				catch (Exception ex)
				{
					failed = true;
					Trace.WriteLine($"[PdfEditor] Render preview page {page + 1}: {ex}");
				}

				await _dispatcher.InvokeAsync(() =>
				{
					_renderCancellation = null;
					if (IsDisposed || !_showPreview) return;
					if (!cancellation.IsCancellationRequested && _preview == preview)
					{
						if (failed) _failedPages.Add(page);
						if (raster != null && MakeRasterRoom(page, raster.PixelCount))
						{
							RemoveRaster(page);
							_rasters.Add(page, raster);
							_cachedPixels += raster.PixelCount;
							TouchRaster(page);
							raster = null;
						}
					}
					Invalidate();
				}, DispatcherPriority.Background).Task.ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (_dispatcher.HasShutdownStarted)
			{
				// No control is left to receive the bitmap.
			}
			catch (Exception ex)
			{
				Trace.WriteLine($"[PdfEditor] Present preview page {page + 1}: {ex}");
			}
			finally
			{
				raster?.Dispose();
				cancellation.Dispose();
			}
		}

		private PdfPageRaster GetRaster(int page)
		{
			return _rasters.TryGetValue(page, out PdfPageRaster raster) ? raster : page == 0 ? _preview.FirstPage : null;
		}

		private void TouchRaster(int page)
		{
			if (_rasterOrder.First?.Value == page) return;
			var node = _rasterOrder.Find(page);
			if (node == null) _rasterOrder.AddFirst(page);
			else
			{
				_rasterOrder.Remove(node);
				_rasterOrder.AddFirst(node);
			}
		}

		private bool MakeRasterRoom(int page, int pixels)
		{
			_rasters.TryGetValue(page, out PdfPageRaster existing);
			int pixelsToReplace = existing?.PixelCount ?? 0;
			int pagesToAdd = existing == null ? 1 : 0;
			// At low zoom a document can fit more than 32 short pages in the viewport.
			int pageLimit = Math.Max(MaxCachedPages, _lastVisible - _firstVisible + 2);
			var node = _rasterOrder.Last;
			while (_cachedPixels - pixelsToReplace + pixels > MaxCachedPixels || _rasters.Count + pagesToAdd > pageLimit)
			{
				while (node != null && (node.Value == page || (node.Value >= _firstVisible && node.Value <= _lastVisible)))
					node = node.Previous;
				if (node == null) return false;

				var previous = node.Previous;
				RemoveRaster(node.Value);
				node = previous;
			}
			return true;
		}

		private void RemoveRaster(int page)
		{
			if (!_rasters.TryGetValue(page, out PdfPageRaster raster)) return;
			_rasters.Remove(page);
			_rasterOrder.Remove(page);
			_cachedPixels -= raster.PixelCount;
			raster.Dispose();
		}

		private void ClearRasters()
		{
			foreach (PdfPageRaster raster in _rasters.Values) raster.Dispose();
			_rasters.Clear();
			_rasterOrder.Clear();
			_failedPages.Clear();
			_cachedPixels = 0;
		}

		private int FindPageAtHeight(int clientY)
		{
			int layoutY = clientY - (VScroll ? DisplayRectangle.Top : 0);
			int first = 0;
			int end = Document.PageCount;
			while (first < end)
			{
				int middle = first + (end - first) / 2;
				if (GetOuterBounds(middle).Bottom <= layoutY) first = middle + 1;
				else end = middle;
			}
			return first;
		}

		internal int GetPageAt(Point point)
		{
			if (!_showPreview || Document == null || !ClientRectangle.Contains(point)) return -1;
			int page = FindPageAtHeight(point.Y);
			return page < Document.PageCount && GetPageClientBounds(page).Contains(point) ? page : -1;
		}

		internal Rectangle GetPageClientBounds(int page)
		{
			// PdfiumViewer 2.13's outer bounds include a 4 px margin and 4 px shadow on each side.
			// Its managed layout keeps scrolling, hit-testing and zoom independent of native rendering.
			const int pageInset = 8;
			Rectangle bounds = GetOuterBounds(page);
			int documentWidth = GetDocumentBounds().Width;
			int clientWidth = Width - (VScroll ? SystemInformation.VerticalScrollBarWidth : 0);
			int left = HScroll ? DisplayRectangle.Left : (clientWidth - documentWidth) / 2;
			bounds.Offset(left + documentWidth / 2, VScroll ? DisplayRectangle.Top : 0);
			bounds.Inflate(-pageInset, -pageInset);
			return bounds;
		}

		private PdfPageLink GetLinkAt(Point point)
		{
			int page = GetPageAt(point);
			if (page < 0 || GetRaster(page) is not { } raster || raster.Links.Count == 0) return null;

			Rectangle bounds = GetPageClientBounds(page);
			float x = (point.X - bounds.X) / (float)bounds.Width;
			float y = (point.Y - bounds.Y) / (float)bounds.Height;
			foreach (var link in raster.Links)
				if (link.Area.Contains(x, y)) return link.Link;
			return null;
		}

		protected override void OnSetCursor(SetCursorEventArgs e)
		{
			if (e.HitTest != HitTest.Client) return;
			if (GetLinkAt(e.Location) != null) e.Cursor = Cursors.Hand;
			else if (HScroll || VScroll) e.Cursor = Cursors.SizeAll;
		}

		protected override void OnMouseDown(MouseEventArgs e)
		{
			_pressedLocation = e.Location;
			_pressedLink = e.Button == MouseButtons.Left ? GetLinkAt(e.Location) : null;
			base.OnMouseDown(e);
		}

		protected override void OnMouseUp(MouseEventArgs e)
		{
			base.OnMouseUp(e);
			PdfPageLink link = _pressedLink;
			_pressedLink = null;
			if (link == null || e.Button != MouseButtons.Left || link != GetLinkAt(e.Location) ||
				Math.Abs(e.X - _pressedLocation.X) > SystemInformation.DragSize.Width ||
				Math.Abs(e.Y - _pressedLocation.Y) > SystemInformation.DragSize.Height) return;

			try
			{
				var args = new LinkClickEventArgs(link);
				OnLinkClick(args);
				if (args.Handled) return;
				if (link.TargetPage is int target) Page = target;
				if (link.Uri != null) Process.Start(link.Uri);
			}
			catch (Exception ex)
			{
				Trace.WriteLine($"[PdfEditor] Open preview link: {ex}");
			}
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				HidePreview();
				_preview = null;
				ClearRasters();
			}
			base.Dispose(disposing);
		}
	}

	// Only the renderer is needed: the editor owns its WPF toolbar and page list.
	internal sealed class PdfPreviewViewer : UserControl
	{
		internal IPdfDocument Document { get; private set; }
		internal PdfPreviewRenderer Renderer { get; } = new() { Dock = DockStyle.Fill, ZoomMode = PdfViewerZoomMode.FitHeight };

		internal void ShowPreview(PdfPreview preview)
		{
			Renderer.ShowPreview(preview);
			Document = preview.Document;
			Renderer.Visible = true;
		}

		internal void HidePreview()
		{
			Renderer.HidePreview();
			Renderer.Visible = false;
			Document = null;
		}

		internal PdfPreviewViewer()
		{
			Renderer.Visible = false;
			Controls.Add(Renderer);
		}
	}
}
