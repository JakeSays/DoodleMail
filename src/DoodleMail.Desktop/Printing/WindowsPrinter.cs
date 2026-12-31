// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using HyperText.Painting.Printing;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Prints on Windows with the print dialog of the system and GDI.
	/// </summary>
	/// <remarks>
	/// Windows does not print PDF files by itself, so each page goes to the printer as a picture in its resolution. The pictures consist of
	/// strips, because a whole page can need more than 100 megabytes.
	/// </remarks>
	internal sealed partial class WindowsPrinter : SystemPrinter
	{
		/// <summary>
		/// The highest resolution of the pictures. GDI enlarges them for printers with a higher one.
		/// </summary>
		const int MaxDotsPerInch = 600;
		const int StripHeight = 256;
		const int BytesPerPixel = 4;

		/// <summary>
		/// Shows the print dialog, lays out the pages for the chosen paper, and prints them.
		/// </summary>
		/// <param name="owner">The window that owns the dialog.</param>
		/// <param name="request">The message and its options.</param>
		/// <param name="cancellationToken">Cancels the layout and removes an incomplete job from the queue.</param>
		/// <returns>A task yielding false if the user canceled the dialog.</returns>
		/// <exception cref="IOException">
		/// The dialog or the printer failed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Printing was canceled through the token.
		/// </exception>
		internal override async Task<bool> PrintAsync (Window owner, PrintRequest request, CancellationToken cancellationToken)
		{
			if (ShowDialog (owner.TryGetPlatformHandle ()?.Handle ?? IntPtr.Zero, request.Options) is not { } choice)
				return false;

			try {
				var pages = await request.LayOut (ReadPaper (choice.Device), cancellationToken);

				await Task.Run (() => PrintPages (choice.Device, pages, choice.Ranges, request.Title, null, cancellationToken), cancellationToken);
				return true;
			} finally {
				DeleteDC (choice.Device);
			}
		}

		/// <summary>
		/// Reads the size of the paper in the printer.
		/// </summary>
		/// <param name="device">The device context of the printer.</param>
		/// <returns>The paper as it is printed, with the edge that the printer cannot print on.</returns>
		internal static PaperSetup ReadPaper (IntPtr device)
		{
			double horizontal = PaperSetup.UnitsPerInch / GetDeviceCaps (device, LogicalPixelsX);
			double vertical = PaperSetup.UnitsPerInch / GetDeviceCaps (device, LogicalPixelsY);
			double width = GetDeviceCaps (device, PhysicalWidth), height = GetDeviceCaps (device, PhysicalHeight);
			double left = GetDeviceCaps (device, PhysicalOffsetX), top = GetDeviceCaps (device, PhysicalOffsetY);
			double right = width - left - GetDeviceCaps (device, HorizontalResolution);
			double bottom = height - top - GetDeviceCaps (device, VerticalResolution);

			return new PaperSetup (width * horizontal, height * vertical,
				Math.Max (0, Math.Max (Math.Max (left, right) * horizontal, Math.Max (top, bottom) * vertical)));
		}

		/// <summary>
		/// Prints pages to a device context.
		/// </summary>
		/// <param name="device">The device context of the printer. The caller deletes it.</param>
		/// <param name="pages">The pages for the paper of the printer.</param>
		/// <param name="ranges">The first and the last number of each range, starting at 1, or an empty list for all pages.</param>
		/// <param name="title">The name of the job in the printer queue.</param>
		/// <param name="output">A file for printers that create one, or null to let the printer ask.</param>
		/// <param name="cancellationToken">Removes the incomplete job from the queue.</param>
		/// <exception cref="IOException">
		/// The printer failed.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Printing was canceled through the token.
		/// </exception>
		internal static void PrintPages (IntPtr device, PaginatedDocument pages, IReadOnlyList<(int First, int Last)> ranges, string title, string? output, CancellationToken cancellationToken)
		{
			var document = new DocumentInfo { Size = Marshal.SizeOf<DocumentInfo> (), Name = title, Output = output };

			Check (StartDoc (device, ref document));

			try {
				foreach (int page in SelectPages (pages.PageSizes.Length, ranges)) {
					Check (StartPage (device));
					DrawPage (device, pages, page, cancellationToken);
					Check (EndPage (device));
				}

				Check (EndDoc (device));
			} catch {
				AbortDoc (device);
				throw;
			}
		}

		/// <summary>
		/// Finds the pages in the ranges from the dialog.
		/// </summary>
		/// <param name="count">The number of pages of the message, which can differ from the one in the preview if the paper is another one.</param>
		/// <param name="ranges">The first and the last number of each range, starting at 1, or an empty list for all pages.</param>
		/// <returns>The pages in the order for the printer, starting at 0.</returns>
		internal static IEnumerable<int> SelectPages (int count, IReadOnlyList<(int First, int Last)> ranges)
		{
			if (ranges.Count == 0)
				return Enumerable.Range (0, count);

			return ranges.SelectMany (range => Enumerable.Range (1, count).Where (number => number >= range.First && number <= range.Last)).Select (number => number - 1);
		}

		static void DrawPage (IntPtr device, PaginatedDocument pages, int page, CancellationToken cancellationToken)
		{
			int resolution = GetDeviceCaps (device, LogicalPixelsX);
			int dotsPerInch = Math.Min (resolution, MaxDotsPerInch);
			double horizontal = resolution / (double) dotsPerInch, vertical = GetDeviceCaps (device, LogicalPixelsY) / (double) dotsPerInch;

			// The origin of the device is the first point that the printer can reach, not the corner of the paper.
			int left = (int) Math.Round (GetDeviceCaps (device, PhysicalOffsetX) / horizontal), top = (int) Math.Round (GetDeviceCaps (device, PhysicalOffsetY) / vertical);
			int width = (int) Math.Ceiling (GetDeviceCaps (device, HorizontalResolution) / horizontal);
			int height = (int) Math.Ceiling (GetDeviceCaps (device, VerticalResolution) / vertical);
			int rowBytes = width * BytesPerPixel;
			var strip = GC.AllocateUninitializedArray<byte> (rowBytes * StripHeight, pinned: true);
			var pixels = Marshal.UnsafeAddrOfPinnedArrayElement (strip, 0);

			for (int y = 0; y < height; y += StripHeight) {
				cancellationToken.ThrowIfCancellationRequested ();

				int rows = Math.Min (StripHeight, height - y);

				pages.DrawPage (page, new Rectangle (left, top + y, width, rows), dotsPerInch, pixels, rowBytes);

				var used = FindUsedArea (strip.AsSpan (0, rowBytes * rows), rowBytes);

				if (used.Height == 0)
					continue;

				// A negative height means that the first row is at the top.
				var header = new BitmapHeader { Size = Marshal.SizeOf<BitmapHeader> (), Width = width, Height = -used.Height, Planes = 1, BitCount = BytesPerPixel * 8 };
				int start = (int) Math.Round (used.X * horizontal), end = (int) Math.Round (used.Right * horizontal);
				int first = (int) Math.Round ((y + used.Y) * vertical), last = (int) Math.Round ((y + used.Bottom) * vertical);

				Check (StretchDIBits (device, start, first, end - start, last - first, used.X, 0, used.Width, used.Height, pixels + used.Y * rowBytes, ref header, 0, SourceCopy));
			}
		}

		/// <summary>
		/// Finds the part of a picture that is not white. The rest would only make the job larger.
		/// </summary>
		/// <param name="pixels">The picture without any space between its rows.</param>
		/// <param name="rowBytes">The number of bytes in a row.</param>
		/// <returns>The smallest rectangle with all colors, which is empty for a white picture.</returns>
		internal static Rectangle FindUsedArea (ReadOnlySpan<byte> pixels, int rowBytes)
		{
			int left = rowBytes, right = 0, top = -1, bottom = 0;

			for (int row = 0; row < pixels.Length / rowBytes; row++) {
				var line = pixels.Slice (row * rowBytes, rowBytes);
				int first = line.IndexOfAnyExcept ((byte) 0xFF);

				if (first < 0)
					continue;

				left = Math.Min (left, first);
				right = Math.Max (right, line.LastIndexOfAnyExcept ((byte) 0xFF) + 1);
				bottom = row + 1;

				if (top < 0)
					top = row;
			}

			if (top < 0)
				return default;

			int start = left / BytesPerPixel;

			return new Rectangle (start, top, (right + BytesPerPixel - 1) / BytesPerPixel - start, bottom - top);
		}

		static void Check (int result)
		{
			// The functions of GDI report errors with zero or a negative number.
			if (result > 0)
				return;

			int error = Marshal.GetLastPInvokeError ();

			if (error == ErrorCanceled)
				throw new OperationCanceledException ();

			throw new IOException (error == 0 ? "The printer did not accept the pages." : new Win32Exception (error).Message);
		}
	}
}
