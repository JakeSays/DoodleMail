// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using AngleSharp.Html.Parser;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Offers plain and formatted paste for the text box or HTML editor that had the keyboard focus.
	/// </summary>
	/// <remarks>
	/// Pastes typed into the HTML editor arrive through <see cref="HtmlEditor.PasteRequested"/>; the owner calls
	/// <see cref="PasteClipboardAsync"/> with its paste preference.
	/// </remarks>
	public partial class PasteOptionsMenu : ContextMenu
	{
		static readonly string[] htmlFormats = ["text/html", "HTML Format"];
		static readonly string[] rtfFormats = ["text/rtf", "Rich Text Format"];

		// The names that FormatNamesAsync adds for formats of Avalonia
		const string Text = "Text";
		const string Files = "Files";
		const string Picture = "Picture";

		HtmlEditor? editor;

		/// <summary>
		/// Initializes the shared clipboard menu.
		/// </summary>
		/// <remarks>
		/// Clipboard formats are checked when the menu opens, not at construction. Attach the editor before opening the menu.
		/// </remarks>
		public PasteOptionsMenu ()
		{
			InitializeComponent ();
		}

		/// <summary>
		/// Gets the context menu style key, so that the menu keeps the theme's context menu appearance.
		/// </summary>
		/// <value>The <see cref="ContextMenu"/> type.</value>
		protected override Type StyleKeyOverride => typeof (ContextMenu);

		/// <summary>
		/// Reports clipboard errors for display in the owning window.
		/// </summary>
		internal event Action<string>? PasteFailed;

		/// <summary>
		/// Gets or sets the element that had the keyboard focus when the menu was opened.
		/// </summary>
		/// <remarks>
		/// A text box receives plain text; anything else, including the document in the editor, targets the attached editor.
		/// </remarks>
		/// <value>The previously focused element, or null to use the attached editor if visible.</value>
		internal IInputElement? Target { get; set; }

		/// <summary>
		/// Sets the HTML editor that formatted pastes go to.
		/// </summary>
		/// <param name="editor">The editor whose window provides the clipboard for the menu.</param>
		internal void Attach (HtmlEditor editor)
		{
			this.editor = editor;
		}

		TextBox? TextTarget => Target as TextBox ?? (Target as Control)?.FindAncestorOfType<TextBox> ();

		HtmlEditor? EditorTarget => TextTarget == null && editor is { IsVisible: true } ? editor : null;

		/// <summary>
		/// Checks clipboard formats when the paste menu opens directly or as a submenu of More.
		/// </summary>
		/// <param name="sender">The paste menu or its submenu in More.</param>
		/// <param name="e">The menu opening event.</param>
		internal async void OnPasteOpened (object? sender, RoutedEventArgs e)
		{
			bool formatted = false, text = false;

			KeepPaste.IsEnabled = MergePaste.IsEnabled = false;
			TextOnlyPaste.IsEnabled = TextTarget != null || EditorTarget != null;

			if (TopLevel.GetTopLevel (editor)?.Clipboard is not { } clipboard)
				return;

			try {
				var formats = await FormatNamesAsync (clipboard);

				text = formats.Any (format => format is "text/plain" or "UTF8_STRING" or "STRING" or "TEXT" or Text or "UnicodeText" or "public.utf8-plain-text");
				formatted = EditorTarget != null && formats.Any (format => format is Files or Picture || htmlFormats.Contains (format) || rtfFormats.Contains (format));
			} catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.ExternalException) {
				PasteFailed?.Invoke ("Cannot read the clipboard: " + ex.Message);
			}

			KeepPaste.IsEnabled = MergePaste.IsEnabled = formatted;
			TextOnlyPaste.IsEnabled = text && (TextTarget != null || EditorTarget != null);
		}

		async void OnTextOnlyPaste (object? sender, RoutedEventArgs e)
		{
			if (TextTarget is { } box) {
				box.Paste ();
				return;
			}

			if (EditorTarget is not { } target || TopLevel.GetTopLevel (target)?.Clipboard is not { } clipboard)
				return;

			try {
				var text = await clipboard.TryGetTextAsync ();

				PasteIntoEditor (target, "", text ?? "", HtmlPasteMode.TextOnly);
			} catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.ExternalException) {
				PasteFailed?.Invoke ("Cannot paste clipboard text: " + ex.Message);
			}
		}

		async void OnFormattedPaste (object? sender, RoutedEventArgs e)
		{
			if (EditorTarget is not { } target)
				return;

			await PasteClipboardAsync (target, sender == MergePaste ? HtmlPasteMode.MergeFormatting : HtmlPasteMode.KeepSourceFormatting);
		}

		/// <summary>
		/// Pastes the system clipboard into an editor with the given mode, falling back to plain text.
		/// </summary>
		/// <remarks>
		/// Formatted paste prefers files, then HTML, and converts RTF if HTML is unavailable. A picture is only pasted if there
		/// is no text. Unsupported content and clipboard read failures are reported through <see cref="PasteFailed"/>.
		/// </remarks>
		/// <param name="target">The editor whose window supplies the clipboard and whose selection receives the paste.</param>
		/// <param name="mode">Whether to preserve source formatting, merge formatting or insert only plain text.</param>
		/// <returns>A task that completes after the paste attempt, or immediately if the editor has no clipboard.</returns>
		internal async Task PasteClipboardAsync (HtmlEditor target, HtmlPasteMode mode)
		{
			if (TopLevel.GetTopLevel (target)?.Clipboard is not { } clipboard)
				return;

			try {
				var formats = await FormatNamesAsync (clipboard);
				bool formatted = mode != HtmlPasteMode.TextOnly;

				// File managers also offer the names of the files as text.
				if (formatted && formats.Contains (Files)) {
					await target.PasteFilesAsync ();
					return;
				}

				var html = formatted ? await ReadHtmlAsync (clipboard, formats) : null;
				var text = await clipboard.TryGetTextAsync ();

				if (formatted && formats.Contains (Picture) && string.IsNullOrEmpty (text) && Document (html ?? "") == null)
					await target.PasteFilesAsync ();
				else
					PasteIntoEditor (target, html ?? "", text ?? "", mode);
			} catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or FormatException or System.Runtime.InteropServices.ExternalException) {
				PasteFailed?.Invoke ("Cannot paste formatted text: " + ex.Message);
			}
		}

		/// <summary>
		/// Applies a paste preference to clipboard data, falling back to plain text when there is no usable formatted text.
		/// </summary>
		/// <param name="target">The editor receiving the paste.</param>
		/// <param name="html">The clipboard HTML, possibly with a Windows clipboard header, or an empty string.</param>
		/// <param name="text">The clipboard text, or an empty string.</param>
		/// <param name="mode">Whether to keep the source formatting, merge it with the formatting at the caret, or paste text only.</param>
		internal void PasteIntoEditor (HtmlEditor target, string html, string text, HtmlPasteMode mode)
		{
			if (mode != HtmlPasteMode.TextOnly && Document (html) is { } document) {
				target.InsertHtml (document, null, mode == HtmlPasteMode.MergeFormatting);
				target.FocusEditor ();
			} else if (text.Length > 0) {
				target.InsertText (text.ReplaceLineEndings ("\n"));
				target.FocusEditor ();
			} else {
				PasteFailed?.Invoke ("The clipboard does not contain supported text.");
			}
		}

		/// <summary>
		/// Extracts the document from clipboard HTML, or returns null when it has no text.
		/// </summary>
		/// <remarks>
		/// The document includes the style sheets of the source, which its formatting may depend on.
		/// </remarks>
		static string? Document (string markup)
		{
			if (string.IsNullOrWhiteSpace (markup))
				return null;

			int tag = markup.IndexOf ('<');
			var html = markup.StartsWith ("Version:", StringComparison.OrdinalIgnoreCase) && tag >= 0 ? markup[tag..] : markup;

			using var parsed = new HtmlParser ().ParseDocument (html);

			return string.IsNullOrWhiteSpace (parsed.Body?.TextContent) ? null : html;
		}

		static async Task<string?> ReadHtmlAsync (IClipboard clipboard, List<string> formats)
		{
			foreach (var format in htmlFormats) {
				if (formats.Contains (format) && Decode (await clipboard.TryGetValueAsync (DataFormat.CreateBytesPlatformFormat (format))) is { } html)
					return html;
			}

			foreach (var format in rtfFormats) {
				if (formats.Contains (format) && Decode (await clipboard.TryGetValueAsync (DataFormat.CreateBytesPlatformFormat (format))) is { } rtf)
					return new RtfToHtml { OutputHtmlFragment = true }.Convert (rtf);
			}

			return null;
		}

		// Platform format names such as text/html, plus own names for the text, file and picture formats of Avalonia.
		static async Task<List<string>> FormatNamesAsync (IClipboard clipboard)
		{
			var formats = await clipboard.GetDataFormatsAsync ();
			var names = formats.Select (format => format.Identifier).ToList ();
			if (formats.Contains (DataFormat.Text))
				names.Add (Text);
			if (formats.Contains (DataFormat.File))
				names.Add (Files);
			if (formats.Contains (DataFormat.Bitmap))
				names.Add (Picture);
			return names;
		}

		static string? Decode (object? data)
		{
			return data switch {
				string text => text,
				byte[] { Length: >= 2 } bytes when bytes[0] == 0xFF && bytes[1] == 0xFE => Encoding.Unicode.GetString (bytes, 2, bytes.Length - 2),
				byte[] bytes => Encoding.UTF8.GetString (bytes).TrimEnd ('\0'),
				_ => null
			};
		}
	}
}
