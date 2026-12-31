// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text;
using HyperText.Painting.Printing;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes a message or draft for the print window.
	/// </summary>
	/// <param name="Title">The subject, which also names the job in the printer queue and the PDF file.</param>
	/// <param name="Header">HTML above the body with the addresses and the subject.</param>
	/// <param name="HasSelection">Whether the user has selected a part of the body and can print only this part.</param>
	/// <param name="Paginate">Lays out the body in pages. The result does not have any pages if the body is no longer available.</param>
	internal sealed record PrintJob (string Title, string Header, bool HasSelection, Func<PrintOptions, CancellationToken, Task<PaginatedDocument>> Paginate)
	{
		const string HeaderStyle = "<!doctype html><style>body{margin:0 8px 12px;font:13px 'Segoe UI',sans-serif;overflow-wrap:break-word}h1{margin:0 0 6px;font-size:18px}</style>";

		/// <summary>
		/// Builds the header above a printed message or draft.
		/// </summary>
		/// <param name="subject">The subject as plain text.</param>
		/// <param name="lines">The labels and values below the subject, as plain text. Lines without a value are left out.</param>
		/// <returns>A complete HTML document. Its styles do not affect the body.</returns>
		internal static string CreateHeader (string subject, IEnumerable<(string Label, string Value)> lines)
		{
			var html = new StringBuilder (HeaderStyle).Append ("<h1>").Append (WebUtility.HtmlEncode (subject)).Append ("</h1>");

			foreach (var (label, value) in lines) {
				if (value.Length != 0)
					html.Append ("<div><b>").Append (WebUtility.HtmlEncode (label)).Append (":</b> ").Append (WebUtility.HtmlEncode (value)).Append ("</div>");
			}

			return html.ToString ();
		}

		/// <summary>
		/// Lists the addresses, the date and the signature findings of a received message.
		/// </summary>
		/// <param name="content">The message as the reader displays it.</param>
		/// <returns>The lines for <see cref="CreateHeader"/>.</returns>
		internal static IEnumerable<(string Label, string Value)> HeaderLines (MessageContent content)
		{
			foreach (var (label, value, _) in content.Headers.Details)
				yield return (label, value);

			foreach (var signature in content.Signatures)
				yield return ("OpenPGP", signature.Summary);
		}
	}
}
