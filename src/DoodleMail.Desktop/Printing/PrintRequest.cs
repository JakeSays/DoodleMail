// SPDX-License-Identifier: GPL-3.0-only

using HyperText.Painting.Printing;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Contains what a printer needs to print a message with the options from the print window.
	/// </summary>
	/// <remarks>
	/// The dialog of the system can change the paper. A printer then asks for new pages instead of scaling those from the preview.
	/// </remarks>
	/// <param name="Title">The name of the job in the printer queue.</param>
	/// <param name="Options">The options from the print window, with which the dialog of the system starts.</param>
	/// <param name="LayOut">Creates the pages for the chosen paper, or for the options of the print window if the paper is null.</param>
	/// <param name="Printer">One of <see cref="SystemPrinter.Names"/>, or null if the system has its own dialog.</param>
	/// <param name="Copies">The number of copies if the system does not have its own dialog.</param>
	internal sealed record PrintRequest (string Title, PrintOptions Options, Func<PaperSetup?, CancellationToken, Task<PaginatedDocument>> LayOut, string? Printer = null, int Copies = 1);
}
