// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Controls;
using HyperText.Painting.Printing;
using Tmds.DBus.Protocol;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Prints the pages of a message with the functions of the operating system.
	/// </summary>
	/// <remarks>
	/// Windows shows its print dialog. On Linux, the desktop does this through its print portal. If there is no portal, the print window
	/// itself offers the printers of CUPS.
	/// </remarks>
	internal abstract class SystemPrinter : IDisposable
	{
		/// <summary>
		/// Gets the printers that the print window offers.
		/// </summary>
		/// <value>The names with the default printer first, or an empty list if the system asks for the printer in its own dialog.</value>
		internal virtual IReadOnlyList<string> Names {
			get { return []; }
		}

		/// <summary>
		/// Finds the best way to print on this system.
		/// </summary>
		/// <returns>A task yielding a printer owned by the caller, or null if there is none.</returns>
		internal static async Task<SystemPrinter?> FindAsync ()
		{
			if (OperatingSystem.IsWindows ())
				return new WindowsPrinter ();

			return await PortalPrinter.OpenAsync (DBusAddress.Session) ?? (SystemPrinter?) await Task.Run (CupsPrinter.Open);
		}

		/// <summary>
		/// Prints a message. This shows the dialog of the system, if there is one.
		/// </summary>
		/// <param name="owner">The window that owns the dialog.</param>
		/// <param name="request">The message and its options.</param>
		/// <param name="cancellationToken">Cancels the layout and the transfer to the printer.</param>
		/// <returns>A task yielding false if the user canceled the dialog. A true result means that the system has accepted the job.</returns>
		/// <exception cref="IOException">
		/// The system could not print the pages.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// Printing was canceled through the token.
		/// </exception>
		internal abstract Task<bool> PrintAsync (Window owner, PrintRequest request, CancellationToken cancellationToken);

		/// <summary>
		/// Writes the pages to a temporary PDF file.
		/// </summary>
		/// <param name="pages">The pages in their final size.</param>
		/// <param name="title">The title of the document.</param>
		/// <param name="cancellationToken">Cancels writing and deletes the file.</param>
		/// <returns>The path of a file that only the current user can read. The caller deletes it.</returns>
		protected static string WriteTemporaryPdf (PaginatedDocument pages, string title, CancellationToken cancellationToken)
		{
			var path = Path.GetTempFileName ();

			try {
				using var stream = new FileStream (path, FileMode.Create, FileAccess.Write, FileShare.None);

				pages.WritePdf (stream, new PdfDetails { Title = title }, null, cancellationToken);
				return path;
			} catch {
				File.Delete (path);
				throw;
			}
		}

		/// <summary>
		/// Releases the connection to the system.
		/// </summary>
		public virtual void Dispose ()
		{
		}
	}
}
