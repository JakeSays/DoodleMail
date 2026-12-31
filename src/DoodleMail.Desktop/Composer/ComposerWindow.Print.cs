// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using Avalonia.Interactivity;
using HyperText.Painting.Printing;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		/// <summary>
		/// Describes the draft for the print window, in the format in which it would be sent.
		/// </summary>
		/// <returns>The subject and the recipients with the current body.</returns>
		internal PrintJob CreatePrintJob ()
		{
			var subject = SubjectField.Text ?? string.Empty;
			var header = PrintJob.CreateHeader (subject, [("To", RecipientText (ToField)), ("Cc", RecipientText (CcField)), ("Bcc", RecipientText (BccField))]);
			var title = subject.Length == 0 ? Localization.Composer.PrintDraft : subject;

			if (FormatList.SelectedIndex == 0)
				return new PrintJob (title, header, HtmlField.HasSelection, HtmlField.PaginateAsync);

			var text = BodyField.Text ?? string.Empty;
			var message = new PrintableDocument ("<!doctype html><div style=\"white-space:pre-wrap\">" + WebUtility.HtmlEncode (text) + "</div>") {
				UserStyleSheet = "body{overflow-wrap:break-word;" + Preferences.User.Typography.ReaderCss (false) + "}"
			};

			return new PrintJob (title, header, false, (options, token) => PaginatedDocument.Create (message, options, token));
		}

		async void OnPrintDraft (object? sender, RoutedEventArgs e)
		{
			await new PrintWindow (Localization.Composer.PrintDraft, CreatePrintJob ()).ShowDialog (this);
		}
	}
}
