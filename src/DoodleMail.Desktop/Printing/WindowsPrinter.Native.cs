// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using System.Runtime.InteropServices;
using HyperText.Painting.Printing;

namespace DoodleMail.Desktop {
	internal sealed partial class WindowsPrinter
	{
		const int HorizontalResolution = 8, VerticalResolution = 10, LogicalPixelsX = 88, LogicalPixelsY = 90;
		const int PhysicalWidth = 110, PhysicalHeight = 111, PhysicalOffsetX = 112, PhysicalOffsetY = 113;
		const int SourceCopy = 0x00CC0020;
		const int ErrorCanceled = 1223;

		const uint PageNumbers = 0x2, NoSelection = 0x4, NoPageNumbers = 0x8, ReturnDevice = 0x100, ReturnDefault = 0x400;
		const uint DriverCopies = 0x40000, NoCurrentPage = 0x800000;
		const uint GeneralPage = 0xFFFFFFFF;
		const uint ResultPrint = 1;
		const int MaxRanges = 32;

		// Places in the structure DEVMODEW
		const int FieldsOffset = 72, OrientationOffset = 76, PaperSizeOffset = 78;
		const int HasOrientation = 0x1, HasPaperSize = 0x2;

		/// <summary>
		/// Shows the print dialog with the paper from the print window.
		/// </summary>
		/// <param name="owner">The handle of the window that owns the dialog.</param>
		/// <param name="options">The options from the print window.</param>
		/// <returns>The device context, which the caller deletes, and the chosen page ranges, or null after cancellation.</returns>
		static (IntPtr Device, (int First, int Last)[] Ranges)? ShowDialog (IntPtr owner, PrintOptions options)
		{
			var ranges = Marshal.AllocHGlobal (MaxRanges * Marshal.SizeOf<PageRange> ());
			var dialog = new PrintDialog {
				Size = Marshal.SizeOf<PrintDialog> (), Owner = owner, StartPage = GeneralPage, Flags = ReturnDefault | NoPageNumbers
			};

			try {
				// The first call only reads the default printer. If there is none, the dialog reports it.
				if (PrintDlgEx (ref dialog) >= 0 && dialog.Mode != IntPtr.Zero)
					ChoosePaper (dialog.Mode, options);

				dialog.Flags = ReturnDevice | DriverCopies | NoSelection | NoCurrentPage;
				dialog.Ranges = ranges;
				dialog.MaxRangeCount = MaxRanges;
				dialog.MinPage = 1;
				dialog.MaxPage = ushort.MaxValue;
				dialog.Copies = 1;

				int result = PrintDlgEx (ref dialog);

				if (result < 0)
					throw new IOException (Marshal.GetExceptionForHR (result)?.Message ?? "The print dialog failed.");

				if (dialog.Result != ResultPrint) {
					if (dialog.Device != IntPtr.Zero)
						DeleteDC (dialog.Device);

					return null;
				}

				return (dialog.Device, (dialog.Flags & PageNumbers) != 0 ? ReadRanges (ranges, dialog.RangeCount) : []);
			} finally {
				Marshal.FreeHGlobal (ranges);
				GlobalFree (dialog.Mode);
				GlobalFree (dialog.Names);
			}
		}

		static void ChoosePaper (IntPtr mode, PrintOptions options)
		{
			var fields = GlobalLock (mode);

			if (fields == IntPtr.Zero)
				return;

			int changed = HasOrientation;
			int index = PaperNames.IndexOf (options.PaperSize);

			Marshal.WriteInt16 (fields, OrientationOffset, (short) (options.IsLandscape ? 2 : 1));

			if (index >= 0) {
				Marshal.WriteInt16 (fields, PaperSizeOffset, PaperNames.All[index].WindowsNumber);
				changed |= HasPaperSize;
			}

			Marshal.WriteInt32 (fields, FieldsOffset, Marshal.ReadInt32 (fields, FieldsOffset) | changed);
			GlobalUnlock (mode);
		}

		static (int First, int Last)[] ReadRanges (IntPtr ranges, uint count)
		{
			var result = new (int, int)[count];

			for (int i = 0; i < result.Length; i++) {
				var range = Marshal.PtrToStructure<PageRange> (ranges + i * Marshal.SizeOf<PageRange> ());

				result[i] = ((int) range.First, (int) range.Last);
			}

			return result;
		}

		[DllImport ("comdlg32.dll", EntryPoint = "PrintDlgExW")]
		static extern int PrintDlgEx (ref PrintDialog dialog);

		[DllImport ("kernel32.dll")]
		static extern IntPtr GlobalLock (IntPtr memory);

		[DllImport ("kernel32.dll")]
		static extern int GlobalUnlock (IntPtr memory);

		[DllImport ("kernel32.dll")]
		static extern IntPtr GlobalFree (IntPtr memory);

		[DllImport ("gdi32.dll")]
		static extern int GetDeviceCaps (IntPtr device, int index);

		[DllImport ("gdi32.dll")]
		static extern int DeleteDC (IntPtr device);

		[DllImport ("gdi32.dll", EntryPoint = "StartDocW", SetLastError = true)]
		static extern int StartDoc (IntPtr device, ref DocumentInfo document);

		[DllImport ("gdi32.dll", SetLastError = true)]
		static extern int StartPage (IntPtr device);

		[DllImport ("gdi32.dll", SetLastError = true)]
		static extern int EndPage (IntPtr device);

		[DllImport ("gdi32.dll", SetLastError = true)]
		static extern int EndDoc (IntPtr device);

		[DllImport ("gdi32.dll")]
		static extern int AbortDoc (IntPtr device);

		[DllImport ("gdi32.dll", SetLastError = true)]
		static extern int StretchDIBits (IntPtr device, int x, int y, int width, int height, int sourceX, int sourceY, int sourceWidth, int sourceHeight,
			IntPtr pixels, ref BitmapHeader header, uint usage, int operation);

		/// <summary>
		/// The structure <c>PRINTDLGEXW</c> for 64-bit Windows.
		/// </summary>
		[StructLayout (LayoutKind.Sequential)]
		struct PrintDialog
		{
			/// <summary>
			/// The size of the structure.
			/// </summary>
			public int Size;
			/// <summary>
			/// The window that owns the dialog.
			/// </summary>
			public IntPtr Owner;
			/// <summary>
			/// The movable memory with the settings of the printer.
			/// </summary>
			public IntPtr Mode;
			/// <summary>
			/// The movable memory with the names of the printer.
			/// </summary>
			public IntPtr Names;
			/// <summary>
			/// The device context for printing.
			/// </summary>
			public IntPtr Device;
			/// <summary>
			/// The options of the dialog, and the choices of the user afterward.
			/// </summary>
			public uint Flags;
			/// <summary>
			/// Reserved options.
			/// </summary>
			public uint Flags2;
			/// <summary>
			/// Excludes parts of the dialog.
			/// </summary>
			public uint ExclusionFlags;
			/// <summary>
			/// The number of page ranges that the user has typed.
			/// </summary>
			public uint RangeCount;
			/// <summary>
			/// The number of page ranges that the memory can hold.
			/// </summary>
			public uint MaxRangeCount;
			/// <summary>
			/// The memory for the page ranges.
			/// </summary>
			public IntPtr Ranges;
			/// <summary>
			/// The smallest page number.
			/// </summary>
			public uint MinPage;
			/// <summary>
			/// The largest page number.
			/// </summary>
			public uint MaxPage;
			/// <summary>
			/// The number of copies.
			/// </summary>
			public uint Copies;
			/// <summary>
			/// The module of a custom template.
			/// </summary>
			public IntPtr Instance;
			/// <summary>
			/// The name of a custom template.
			/// </summary>
			public IntPtr Template;
			/// <summary>
			/// The object that receives messages of the dialog.
			/// </summary>
			public IntPtr Callback;
			/// <summary>
			/// The number of additional pages of the dialog.
			/// </summary>
			public uint PropertyPageCount;
			/// <summary>
			/// The additional pages of the dialog.
			/// </summary>
			public IntPtr PropertyPages;
			/// <summary>
			/// The page that is visible first.
			/// </summary>
			public uint StartPage;
			/// <summary>
			/// The button that closed the dialog.
			/// </summary>
			public uint Result;
		}

		/// <summary>
		/// The structure <c>PRINTPAGERANGE</c>.
		/// </summary>
		[StructLayout (LayoutKind.Sequential)]
		struct PageRange
		{
			/// <summary>
			/// The first page, starting at 1.
			/// </summary>
			public uint First;
			/// <summary>
			/// The last page.
			/// </summary>
			public uint Last;
		}

		/// <summary>
		/// The structure <c>DOCINFOW</c>.
		/// </summary>
		[StructLayout (LayoutKind.Sequential, CharSet = CharSet.Unicode)]
		struct DocumentInfo
		{
			/// <summary>
			/// The size of the structure.
			/// </summary>
			public int Size;
			/// <summary>
			/// The name of the job in the printer queue.
			/// </summary>
			[MarshalAs (UnmanagedType.LPWStr)] public string Name;
			/// <summary>
			/// The file for a printer that creates one, or null.
			/// </summary>
			[MarshalAs (UnmanagedType.LPWStr)] public string? Output;
			/// <summary>
			/// The type of the data, or null.
			/// </summary>
			[MarshalAs (UnmanagedType.LPWStr)] public string? DataType;
			/// <summary>
			/// Additional options.
			/// </summary>
			public uint Type;
		}

		/// <summary>
		/// The structure <c>BITMAPINFOHEADER</c>.
		/// </summary>
		[StructLayout (LayoutKind.Sequential)]
		struct BitmapHeader
		{
			/// <summary>
			/// The size of the structure.
			/// </summary>
			public int Size;
			/// <summary>
			/// The number of pixels in a row.
			/// </summary>
			public int Width;
			/// <summary>
			/// The number of rows, which is negative if the first one is at the top.
			/// </summary>
			public int Height;
			/// <summary>
			/// Always 1.
			/// </summary>
			public short Planes;
			/// <summary>
			/// The number of bits of a pixel.
			/// </summary>
			public short BitCount;
			/// <summary>
			/// Zero for pixels without compression.
			/// </summary>
			public int Compression;
			/// <summary>
			/// Can be zero without compression.
			/// </summary>
			public int ImageSize;
			/// <summary>
			/// The intended resolution, or zero.
			/// </summary>
			public int HorizontalResolution;
			/// <summary>
			/// The intended resolution, or zero.
			/// </summary>
			public int VerticalResolution;
			/// <summary>
			/// The number of colors in a table, or zero.
			/// </summary>
			public int ColorCount;
			/// <summary>
			/// The number of important colors in a table, or zero.
			/// </summary>
			public int ImportantColorCount;
		}
	}
}
