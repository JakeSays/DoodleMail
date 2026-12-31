// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using HyperText.Painting.Printing;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Prints directly with CUPS on Linux desktops without a print portal.
	/// </summary>
	/// <remarks>
	/// CUPS has no dialog, so the print window offers its printers and the number of copies.
	/// </remarks>
	internal sealed class CupsPrinter : SystemPrinter
	{
		const string Library = "libcups.so.2";

		readonly string[] names;

		CupsPrinter (string[] names)
		{
			this.names = names;
		}

		/// <summary>
		/// Gets the names of the printer queues.
		/// </summary>
		/// <value>The names with the default printer first. The list has at least one entry.</value>
		internal override IReadOnlyList<string> Names {
			get { return names; }
		}

		/// <summary>
		/// Asks CUPS for its printers. This can take a moment if the server is another computer.
		/// </summary>
		/// <returns>The printers, or null if CUPS is not installed or does not have any.</returns>
		internal static CupsPrinter? Open ()
		{
			try {
				int count = cupsGetDests (out var destinations);

				try {
					var names = ReadNames (destinations, count);

					return names.Length == 0 ? null : new CupsPrinter (names);
				} finally {
					cupsFreeDests (count, destinations);
				}
			} catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) {
				Trace.TraceInformation ("CUPS is not available ({0}).", ex.GetType ().Name);
				return null;
			}
		}

		/// <summary>
		/// Sends the pages to the chosen printer as a PDF file.
		/// </summary>
		/// <param name="owner">Not used, because CUPS has no dialog.</param>
		/// <param name="request">The message, its options, the printer and the number of copies.</param>
		/// <param name="cancellationToken">Cancels the layout. The transfer itself is short.</param>
		/// <returns>A task yielding true when CUPS has added the job to its queue.</returns>
		/// <exception cref="IOException">
		/// CUPS did not accept the job.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Printing was canceled through the token.
		/// </exception>
		internal override async Task<bool> PrintAsync (Window owner, PrintRequest request, CancellationToken cancellationToken)
		{
			var pages = await request.LayOut (null, cancellationToken);

			await Task.Run (() => {
				var path = WriteTemporaryPdf (pages, request.Title, cancellationToken);

				try {
					cancellationToken.ThrowIfCancellationRequested ();
					Send (request.Printer ?? names[0], path, request.Title, CreateOptions (request.Options, request.Copies));
				} finally {
					File.Delete (path);
				}
			}, cancellationToken);

			return true;
		}

		/// <summary>
		/// Describes the paper and the copies for CUPS.
		/// </summary>
		/// <param name="options">The options from the print window.</param>
		/// <param name="copies">The number of copies.</param>
		/// <returns>The names and values of the options. The pages are already turned for landscape.</returns>
		internal static (string Name, string Value)[] CreateOptions (PrintOptions options, int copies)
		{
			return [
				("media", PaperNames.Find (options.PaperSize).StandardName),
				("copies", copies.ToString (CultureInfo.InvariantCulture))
			];
		}

		static string[] ReadNames (IntPtr destinations, int count)
		{
			var names = new List<string> ();
			int size = Marshal.SizeOf<Destination> ();

			for (int i = 0; i < count; i++) {
				var destination = Marshal.PtrToStructure<Destination> (destinations + i * size);
				var name = Marshal.PtrToStringUTF8 (destination.Name);

				// An instance is a second entry for the same printer with other options.
				if (name == null || destination.Instance != IntPtr.Zero)
					continue;

				if (destination.IsDefault != 0)
					names.Insert (0, name);
				else
					names.Add (name);
			}

			return names.ToArray ();
		}

		static void Send (string printer, string path, string title, (string Name, string Value)[] settings)
		{
			var options = IntPtr.Zero;
			int count = 0;

			foreach (var (name, value) in settings)
				count = cupsAddOption (name, value, count, ref options);

			try {
				if (cupsPrintFile (printer, path, title, count, options) == 0)
					throw new IOException (Marshal.PtrToStringUTF8 (cupsLastErrorString ()) ?? "CUPS did not accept the job.");
			} finally {
				cupsFreeOptions (count, options);
			}
		}

		[DllImport (Library)]
		static extern int cupsGetDests (out IntPtr destinations);

		[DllImport (Library)]
		static extern void cupsFreeDests (int count, IntPtr destinations);

		[DllImport (Library)]
		static extern int cupsAddOption ([MarshalAs (UnmanagedType.LPUTF8Str)] string name, [MarshalAs (UnmanagedType.LPUTF8Str)] string value, int count, ref IntPtr options);

		[DllImport (Library)]
		static extern void cupsFreeOptions (int count, IntPtr options);

		[DllImport (Library)]
		static extern int cupsPrintFile ([MarshalAs (UnmanagedType.LPUTF8Str)] string printer, [MarshalAs (UnmanagedType.LPUTF8Str)] string path,
			[MarshalAs (UnmanagedType.LPUTF8Str)] string title, int count, IntPtr options);

		[DllImport (Library)]
		static extern IntPtr cupsLastErrorString ();

		/// <summary>
		/// The structure <c>cups_dest_t</c>.
		/// </summary>
		[StructLayout (LayoutKind.Sequential)]
		struct Destination
		{
			/// <summary>
			/// The name of the printer queue.
			/// </summary>
			public IntPtr Name;
			/// <summary>
			/// The name of a variant with other options, or zero.
			/// </summary>
			public IntPtr Instance;
			/// <summary>
			/// Not zero for the default printer.
			/// </summary>
			public int IsDefault;
			/// <summary>
			/// The number of saved options.
			/// </summary>
			public int OptionCount;
			/// <summary>
			/// The saved options.
			/// </summary>
			public IntPtr Options;
		}
	}
}
