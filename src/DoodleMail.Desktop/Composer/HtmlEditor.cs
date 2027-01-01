// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HyperText.Dom.Elements;
using HyperText.Editing.Cleaning;
using HyperText.Editing.Commands;
using HyperText.Editing.Formats;
using HyperText.Editing.Images;
using HyperText.Editing.Paragraphs;
using HyperText.Editing.State;
using HyperText.Editing.Typing;
using HyperText.Painting;
using HyperText.Painting.Printing;
using HyperText.Ui.Avalonia.Email;
using HyperText.Ui.Avalonia.Menus;
using HyperText.Ui.Avalonia.Transfer;
using HyperText.Ui.Common.Editor;
using HyperText.Ui.Common.Html;
using HyperText.Ui.Common.Menus;
using DrawingColor = System.Drawing.Color;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes the formatting at the caret or selection of an <see cref="HtmlEditor"/>.
	/// </summary>
	/// <remarks>
	/// Each selection report replaces the previous snapshot. A collapsed selection describes the formatting
	/// for subsequent typing; it does not imply that the document is blank.
	/// </remarks>
	/// <param name="Bold">Whether the selection is bold.</param>
	/// <param name="Italic">Whether the selection is italic.</param>
	/// <param name="Underline">Whether the selection is underlined.</param>
	/// <param name="Strike">Whether the selection is struck through.</param>
	/// <param name="Subscript">Whether the selection is subscript.</param>
	/// <param name="Superscript">Whether the selection is superscript.</param>
	/// <param name="Bullets">Whether the caret is in a bulleted list.</param>
	/// <param name="Numbering">Whether the caret is in a numbered list.</param>
	/// <param name="Family">The first font family, unquoted, or null if the selection uses several fonts.</param>
	/// <param name="Size">The font size in points, or null if the selection uses several sizes.</param>
	/// <param name="Link">Whether the caret or the whole selection is inside a hyperlink.</param>
	/// <param name="Empty">Whether the selection is collapsed to a caret.</param>
	/// <param name="Align">The CSS text alignment of the selected paragraphs, or an empty string if they differ.</param>
	/// <param name="RightToLeft">Whether the selected paragraphs read right to left.</param>
	/// <param name="Color">The text color as <c>#rrggbb</c>, or an empty string if the selection uses several colors.</param>
	internal sealed record HtmlEditorState (bool Bold, bool Italic, bool Underline, bool Strike, bool Subscript, bool Superscript,
		bool Bullets, bool Numbering, string? Family, double? Size, bool Link, bool Empty, string Align, bool RightToLeft, string Color);

	/// <summary>
	/// A detached snapshot of an <see cref="HtmlEditor"/> body.
	/// </summary>
	/// <remarks>
	/// Both renderings come from the same state of the document. The picture array keeps referenced resources available
	/// for MIME serialization even after the editor closes.
	/// </remarks>
	/// <param name="Html">The body fragment; editor pictures are referenced as <c>cid:</c> URLs of their <see cref="ComposerPicture.ContentId"/>.</param>
	/// <param name="Text">The plain-text rendering, with the alternative text of pictures in brackets.</param>
	/// <param name="Pictures">The distinct editor pictures the fragment references.</param>
	internal sealed record HtmlEditorContent (string Html, string Text, ComposerPicture[] Pictures)
	{
		/// <summary>
		/// Gets the document type for the fragment, because the design of a quoted original depends on it.
		/// </summary>
		/// <value>The declaration to put in front of the document, or an empty string if there is none.</value>
		internal string Doctype { get; init; } = string.Empty;
	}

	/// <summary>
	/// Reports the text typed before the caret so that the owner can offer emoji completions.
	/// </summary>
	/// <remarks>
	/// The text and position are a snapshot. Use <see cref="HtmlEditor.ReplaceBeforeCaret"/> to check
	/// that a suggested completion still applies before replacing the typed shortcut.
	/// </remarks>
	internal sealed class HtmlEmojiQueryEventArgs : EventArgs
	{
		/// <summary>
		/// Creates the event data for one typed letter.
		/// </summary>
		/// <param name="before">The end of the paragraph text preceding the caret, including the new letter.</param>
		/// <param name="caret">The caret bounds in the editor's coordinate system.</param>
		internal HtmlEmojiQueryEventArgs (string before, Rect caret)
		{
			Before = before;
			Caret = caret;
		}

		/// <summary>
		/// Gets the text available for matching an emoji shortcut.
		/// </summary>
		/// <value>Up to 32 characters preceding the caret in the same paragraph.</value>
		internal string Before { get; }

		/// <summary>
		/// Gets the anchor for the emoji suggestions popup.
		/// </summary>
		/// <value>The caret rectangle relative to the editor control, in device-independent pixels.</value>
		internal Rect Caret { get; }
	}

	/// <summary>
	/// Edits a message body as HTML.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The editing itself is the work of an <see cref="EmailEditor"/>, which neither runs scripts nor opens connections.
	/// Pictures come from memory, so remote images never load. Each picture has a separate MIME identity; only its
	/// <c>cid:</c> reference is serialized.
	/// </para>
	/// <para>
	/// Loading a body takes place in the background. Methods that only change the document wait for it on their own, and
	/// asynchronous methods read the document afterwards. Events are raised on the UI thread.
	/// </para>
	/// </remarks>
	internal sealed class HtmlEditor : Border
	{
		/// <summary>
		/// The class of the element that contains the original of a response. The default signature goes above it.
		/// </summary>
		const string OriginalClass = "htmlcontrol-quote";

		const string PictureScheme = "cid:";
		const int MaxPictureWidth = 800;
		const int EmojiTextLength = 32;

		static readonly Regex styleAddress = new Regex (@"url\(\s*(?:""(?<address>[^""]*)""|'(?<address>[^']*)'|(?<address>[^""'()\s]*))\s*\)",
			RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

		readonly EmailEditor view = new EmailEditor {
			AcceptsTab = false,
			Limits = new HtmlLimits (maximumPasteSize: ComposerPicture.MaxBytes),
			PersonalDictionaryPath = Path.Combine (Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "PersonalDictionary.txt"),
			UnsupportedDarkMode = UnsupportedDarkMode.Recolor
		};
		readonly ComposerPictureProvider pictures = new ComposerPictureProvider ();
		readonly Dictionary<string, ComposerPicture> embedded = new Dictionary<string, ComposerPicture> (StringComparer.Ordinal);

		Task pending = Task.CompletedTask;
		string? emojiText;
		bool suggestEmoji;
		bool loadingSignature;
		int signatureChanges;
		bool closed;

		/// <summary>
		/// Creates an empty editor.
		/// </summary>
		/// <remarks>
		/// The containing window must call <see cref="Close"/> when it closes, even if a body is still loading.
		/// </remarks>
		public HtmlEditor ()
		{
			this.Bind (BackgroundProperty, this.GetResourceObservable ("ApplicationBackgroundBrush"));

			var scroller = new ScrollViewer { Content = view, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };

			view.ResourceProvider = pictures;
			MessageMenuLabels.Apply (view.MenuLabels);
			view.StateChanged += OnStateChanged;
			view.ContentChanged += OnContentChanged;
			view.TextTyped += OnTextTyped;
			view.LostFocus += (_, _) => CloseEmojiQuery ();
			view.MenuOpening += OnMenuOpening;
			view.FilesReceived += (_, e) => AttachmentRequested?.Invoke (this, e);
			view.AddHandler (KeyDownEvent, OnViewKeyDown, RoutingStrategies.Tunnel);
			scroller.ScrollChanged += (_, _) => CloseEmojiQuery ();
			PropertyChanged += (_, e) => {
				if (e.Property == BackgroundProperty)
					ApplyDefaults ();
			};
			ActualThemeVariantChanged += (_, _) => ApplyDefaults ();
			ResourcesChanged += (_, _) => ApplyDefaults ();

			Child = scroller;
			ApplyDefaults ();
			Run (view.StartDocument);
		}

		/// <summary>
		/// Raised when the formatting at the caret may have changed.
		/// </summary>
		internal event EventHandler<HtmlEditorState>? StateChanged;

		/// <summary>
		/// Raised after the user or a command changed the document.
		/// </summary>
		/// <remarks>
		/// Loading a body and setting the default signature do not raise this event.
		/// </remarks>
		internal event EventHandler? ContentChanged;

		/// <summary>
		/// Raised after a letter was typed, with the text before the caret, for emoji completion.
		/// </summary>
		internal event EventHandler<HtmlEmojiQueryEventArgs>? EmojiQuery;

		/// <summary>
		/// Raised when an emoji completion offered for an earlier <see cref="EmojiQuery"/> no longer applies.
		/// </summary>
		internal event EventHandler? EmojiClosed;

		/// <summary>
		/// Raised when the user pastes; the editor inserts nothing itself, so the owner applies its paste mode.
		/// </summary>
		internal event EventHandler? PasteRequested;

		/// <summary>
		/// Raised when the user drops or pastes files that are not pictures, so that the owner can attach them.
		/// </summary>
		internal event EventHandler<FilesReceivedEventArgs>? AttachmentRequested;

		/// <summary>
		/// Gets the formatting at the caret or selection.
		/// </summary>
		/// <value>The latest selection report, or null before the first <see cref="StateChanged"/> event.</value>
		internal HtmlEditorState? State { get; private set; }

		/// <summary>
		/// Gets the default font family for unformatted text.
		/// </summary>
		/// <value>The configured font family, initially <c>sans-serif</c>.</value>
		internal string DefaultFamily { get; private set; } = "sans-serif";

		/// <summary>
		/// Gets the default font size, in points, for unformatted text.
		/// </summary>
		/// <value>The configured size, initially 12 points.</value>
		internal double DefaultPoints { get; private set; } = 12;

		/// <summary>
		/// Sets the default font of unformatted text, as the composing font preference does.
		/// </summary>
		/// <param name="family">The family to use where the document specifies no font.</param>
		/// <param name="points">The default type size in points.</param>
		internal void SetDefaultFont (string family, double points)
		{
			DefaultFamily = family;
			DefaultPoints = points;
			ApplyDefaults ();
		}

		/// <summary>
		/// Configures the automatic formatting applied while typing.
		/// </summary>
		/// <remarks>
		/// The options mirror the Auto format options dialog; emoji suggestions only control whether <see cref="EmojiQuery"/> is raised.
		/// Typed addresses always become links.
		/// </remarks>
		/// <param name="ordinals">Whether to superscript ordinal suffixes.</param>
		/// <param name="dashes">Whether to replace typed hyphens with dashes.</param>
		/// <param name="fractions">Whether to convert typed fractions to fraction characters.</param>
		/// <param name="bullets">Whether bullet markers start bulleted lists.</param>
		/// <param name="numbering">Whether number markers start numbered lists.</param>
		/// <param name="lines">Whether repeated punctuation inserts a horizontal rule.</param>
		/// <param name="emoji">Whether to notify the owner of potential emoji shortcuts.</param>
		internal void SetAutoFormat (bool ordinals, bool dashes, bool fractions, bool bullets, bool numbering, bool lines, bool emoji)
		{
			suggestEmoji = emoji;
			view.AutomaticFormats = AutomaticFormats.Links |
				(ordinals ? AutomaticFormats.Ordinals : AutomaticFormats.None) |
				(dashes ? AutomaticFormats.Dashes : AutomaticFormats.None) |
				(fractions ? AutomaticFormats.Fractions : AutomaticFormats.None) |
				(bullets ? AutomaticFormats.BulletedLists : AutomaticFormats.None) |
				(numbering ? AutomaticFormats.NumberedLists : AutomaticFormats.None) |
				(lines ? AutomaticFormats.HorizontalLines : AutomaticFormats.None);
		}

		/// <summary>
		/// Replaces the document with HTML and places the caret at the start.
		/// </summary>
		/// <param name="html">A fragment or complete document. Scripts, frames and content that the user could not see are removed.</param>
		/// <param name="pictures">Pictures that <c>cid:</c> references in <paramref name="html"/> may name.</param>
		internal void SetHtml (string html, IEnumerable<ComposerPicture>? pictures = null)
		{
			this.pictures.Add (pictures);
			Run (() => string.IsNullOrWhiteSpace (html) ? view.StartDocument () : view.Load (html));
		}

		/// <summary>
		/// Replaces the document with plain text, one block per line.
		/// </summary>
		/// <param name="text">The new body, including any literal markup characters and blank lines.</param>
		/// <param name="response">Whether everything after the leading blank lines is the original of a reply or forward.</param>
		internal void SetText (string text, bool response = false)
		{
			var original = response ? text.TrimStart ('\r', '\n') : string.Empty;

			if (original.Length == 0) {
				SetHtml (text.Length == 0 ? string.Empty : TextToHtml (text));
				return;
			}

			int blankLines = text[..^original.Length].Count (c => c == '\n');

			SetHtml (string.Concat (Enumerable.Repeat ("<div><br></div>", blankLines)) +
				"<div class=\"" + OriginalClass + "\">" + TextToHtml (original) + "</div>");
		}

		/// <summary>
		/// Replaces the document with a response: empty lines for the new text, and below them the original with its formatting.
		/// </summary>
		/// <remarks>
		/// Embedded pictures of the original become pictures of this document. Remote ones keep their addresses, and only those that
		/// the reader has downloaded are visible.
		/// </remarks>
		/// <param name="message">The original to quote or forward.</param>
		internal void SetResponse (QuotedMessage message)
		{
			pictures.AddOriginal (message);
			Run (() => message.IsForwarded ? view.StartForward (message.Html, message.Introduction) : view.StartReply (message.Html, message.Introduction));
		}

		/// <summary>
		/// Converts plain text to editor blocks, one <c>div</c> per line.
		/// </summary>
		/// <param name="text">The plain text to encode, with any standard line endings.</param>
		/// <returns>An HTML fragment that preserves blank lines and runs of spaces without interpreting markup.</returns>
		internal static string TextToHtml (string text)
		{
			var html = new StringBuilder ();

			foreach (var line in text.ReplaceLineEndings ("\n").Split ('\n')) {
				var encoded = WebUtility.HtmlEncode (line);

				// Keep runs of spaces and those at the start visible, as the plain-text editor showed them.
				encoded = encoded.Replace ("  ", " \u00a0");
				if (encoded.StartsWith (' '))
					encoded = "\u00a0" + encoded[1..];
				html.Append ("<div>").Append (encoded.Length == 0 ? "<br>" : encoded).Append ("</div>");
			}

			return html.ToString ();
		}

		/// <summary>
		/// Reads the document as a detached snapshot for saving or sending.
		/// </summary>
		/// <remarks>
		/// Preserved remote image URLs remain in the markup but do not cause a download or add a MIME resource.
		/// Pictures that the user pasted or dropped are converted to PNG if mail readers may not show their format.
		/// </remarks>
		/// <returns>A task yielding the HTML fragment, plain text and referenced inline pictures.</returns>
		/// <exception cref="InvalidOperationException">
		/// The editor could not load the body.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// A pasted or dropped picture cannot be converted or is too large to send.
		/// </exception>
		/// <exception cref="OperationCanceledException">
		/// The editor closed before the snapshot was read.
		/// </exception>
		internal async Task<HtmlEditorContent> CaptureAsync ()
		{
			await WaitAsync ();

			// An empty document in place of one that failed to load would overwrite the saved draft.
			var message = view.CreateMessage () ?? throw new InvalidOperationException ("The message body could not be loaded.");
			var used = new List<ComposerPicture> ();
			var html = message.Html;

			foreach (var image in message.EmbeddedImages) {
				if (!embedded.TryGetValue (image.ContentId, out var picture))
					embedded[image.ContentId] = picture = ReadPicture (image);

				// Style attributes can refer to a picture as well.
				html = html.Replace (PictureScheme + image.ContentId, PictureScheme + picture.ContentId, StringComparison.Ordinal);
				used.Add (picture);
			}

			using var document = new HtmlParser ().ParseDocument (html);

			foreach (var element in document.QuerySelectorAll ("[src],[background],[style*='url(']").ToArray ())
				LinkPictures (element, used);

			return new HtmlEditorContent (document.Body!.InnerHtml, message.PlainText.TrimEnd ('\n'), used.ToArray ()) {
				Doctype = document.Doctype?.ToHtml () ?? string.Empty
			};
		}

		/// <summary>
		/// Makes an element refer to the pictures that are sent with the message, and removes an image whose picture is missing.
		/// </summary>
		void LinkPictures (IElement element, List<ComposerPicture> used)
		{
			foreach (var name in new[] { "src", "background" }) {
				if (element.GetAttribute (name) is not { } address)
					continue;

				if (LinkPicture (address, used) is { } link) {
					// The editor keeps the number of pixels of a sharper picture next to the same address.
					if (element.GetAttribute ("srcset") is { } sources && sources.StartsWith (address + " ", StringComparison.Ordinal))
						element.SetAttribute ("srcset", link + sources[address.Length..]);

					element.SetAttribute (name, link);
				} else if (element.LocalName == "img" && address.StartsWith (PictureScheme, StringComparison.OrdinalIgnoreCase)) {
					element.Remove ();
				}
			}

			if (element.GetAttribute ("style") is { } style) {
				var linked = styleAddress.Replace (style, match => LinkPicture (match.Groups["address"].Value, used) is { } link ? $"url(\"{link}\")" : match.Value);

				if (linked != style)
					element.SetAttribute ("style", linked);
			}
		}

		string? LinkPicture (string address, List<ComposerPicture> used)
		{
			if (used.Exists (picture => address == PictureScheme + picture.ContentId))
				return address;

			if (pictures.Find (address) is not { } known)
				return null;

			if (!used.Contains (known))
				used.Add (known);

			return PictureScheme + known.ContentId;
		}

		/// <summary>
		/// Reads the plain-text rendering of the document.
		/// </summary>
		/// <param name="excludeQuotes">Whether to omit block quotes and the original of a response.</param>
		/// <returns>A task yielding the body text with the alternative text of pictures in brackets.</returns>
		/// <exception cref="OperationCanceledException">
		/// The editor closed before the text was read.
		/// </exception>
		internal async Task<string> GetTextAsync (bool excludeQuotes = false)
		{
			await WaitAsync ();

			return view.GetPlainText (!excludeQuotes).TrimEnd ('\n');
		}

		/// <summary>
		/// Checks whether the document has no text, pictures, tables or lines.
		/// </summary>
		/// <returns>A task yielding true if the document contains only empty formatting or whitespace.</returns>
		/// <exception cref="OperationCanceledException">
		/// The editor closed before the check completed.
		/// </exception>
		internal async Task<bool> IsBlankAsync ()
		{
			await WaitAsync ();

			return view.IsEmpty;
		}

		/// <summary>
		/// Runs an editing command on the selection or caret.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The commands without an argument are <c>bold</c>, <c>italic</c>, <c>underline</c>, <c>strikeThrough</c>, <c>subscript</c>,
		/// <c>superscript</c>, <c>insertUnorderedList</c>, <c>insertOrderedList</c>, <c>indent</c>, <c>outdent</c>, <c>justifyLeft</c>,
		/// <c>justifyCenter</c>, <c>justifyRight</c>, <c>justifyFull</c>, <c>undo</c> and <c>redo</c>.
		/// </para>
		/// <para>
		/// The others take <c>fontName</c> (a CSS font family), <c>fontSize</c> (a size in points), <c>foreColor</c> (<c>#rrggbb</c> or
		/// <c>inherit</c>), <c>hiliteColor</c> (<c>#rrggbb</c> or <c>transparent</c>), <c>lineHeight</c> (a multiple of the font size),
		/// <c>direction</c> (<c>ltr</c> or <c>rtl</c>) and <c>style</c> (Normal, Heading 1–3, Quote or Clear formatting).
		/// </para>
		/// </remarks>
		/// <param name="name">The name of the command.</param>
		/// <param name="value">The string or numeric argument, or null when the command takes no argument.</param>
		/// <exception cref="ArgumentException">
		/// The command does not exist, or its argument is missing or unknown.
		/// </exception>
		internal void ExecCommand (string name, object? value = null)
		{
			if (name == "style") {
				ArgumentNullException.ThrowIfNull (value);
				Run (() => ApplyStyle ((string) value));
				return;
			}

			var command = CreateCommand (name, value);

			Run (() => view.Execute (command));
		}

		/// <summary>
		/// Replaces the selection with HTML.
		/// </summary>
		/// <param name="html">The fragment or document to insert. Remote images are replaced by their alternative text.</param>
		/// <param name="pictures">Pictures that <c>cid:</c> references in <paramref name="html"/> may name.</param>
		/// <param name="merge">Whether to drop fonts, sizes and colors so that the text takes the formatting at the caret.</param>
		internal void InsertHtml (string html, IEnumerable<ComposerPicture>? pictures = null, bool merge = false)
		{
			this.pictures.Add (pictures);

			var markup = WithoutRemotePictures (html);

			Run (() => view.InsertHtml (markup, merge ? PasteMode.MatchDestination : PasteMode.KeepFormatting));
		}

		/// <summary>
		/// Sets the automatic signature, leaving a manually edited or deleted signature alone.
		/// </summary>
		/// <remarks>
		/// The signature goes above the original of a response, or else to the end of the document.
		/// </remarks>
		/// <param name="signature">The sending account's default, or null to remove the previous default.</param>
		internal void SetDefaultSignature (MailSignature? signature)
		{
			var markup = string.Empty;

			if (signature != null) {
				pictures.Add (signature.Pictures);
				markup = WithoutRemotePictures (signature.Html);
			}

			Run (() => LoadSignatureAsync (markup));
		}

		/// <summary>
		/// Replaces the selection with plain text.
		/// </summary>
		/// <param name="text">The literal text to insert without interpreting it as HTML.</param>
		internal void InsertText (string text)
		{
			Run (() => view.Execute (EditCommands.InsertText (text)));
		}

		/// <summary>
		/// Inserts literal reply text at the start without replacing a selection or reloading the document.
		/// </summary>
		/// <param name="text">The reviewed suggestion, with any standard line endings.</param>
		internal void PrependReply (string text)
		{
			Run (() => {
				var document = view.Document;
				var body = document?.Body ?? throw new InvalidOperationException ("The message body could not be loaded.");

				// A new reply already has two blank lines before the signature or quote.
				var separator = body.FirstChild switch {
					null => "",
					DivElement { FirstChild: LineBreakElement { NextSibling: null } } line =>
						line.NextSibling is null or { FirstChild: LineBreakElement } ? "" : "\n",
					_ => "\n\n"
				};

				document.Selection.Collapse (body);
				view.Execute (EditCommands.InsertText (text + separator));
			});
		}

		/// <summary>
		/// Inserts a picture at the caret, scaled down to at most 800 pixels wide.
		/// </summary>
		/// <remarks>
		/// Only the displayed width is limited. The editor keeps the original bytes for use in the outgoing MIME part.
		/// </remarks>
		/// <param name="picture">The picture to insert.</param>
		/// <returns>A task yielding false if the editor cannot display the picture.</returns>
		/// <exception cref="OperationCanceledException">
		/// The editor closed before the picture was inserted.
		/// </exception>
		internal async Task<bool> InsertPictureAsync (ComposerPicture picture)
		{
			bool inserted = false;

			Run (async () => inserted = await view.InsertImage (picture.Bytes, picture.Name, "Picture", MaxPictureWidth));
			await WaitAsync ();

			return inserted;
		}

		/// <summary>
		/// Inserts an empty bordered table and moves the caret into its first cell.
		/// </summary>
		/// <param name="rows">The number of rows to create.</param>
		/// <param name="columns">The number of cells in each row.</param>
		internal void InsertTable (int rows, int columns)
		{
			Run (() => view.Execute (EditCommands.InsertTable (rows, columns)));
		}

		/// <summary>
		/// Pastes files and pictures from the system clipboard, or its text if there are none.
		/// </summary>
		/// <remarks>
		/// Pictures become a part of the document. Other files are reported through <see cref="AttachmentRequested"/>.
		/// </remarks>
		/// <returns>A task that completes after the paste attempt.</returns>
		internal Task PasteFilesAsync ()
		{
			return view.Paste (PasteMode.KeepFormatting);
		}

		/// <summary>
		/// Reads the link at the caret or selection.
		/// </summary>
		/// <returns>The link's text and destination, or the selected text and null outside a link.</returns>
		internal (string Text, string? Href) GetLink ()
		{
			var text = view.State?.Text;

			return (text?.LinkText ?? view.SelectedText, text?.Link);
		}

		/// <summary>
		/// Replaces the selected link, or the selection, with a link and moves the caret after it.
		/// </summary>
		/// <param name="text">The caption displayed in the body.</param>
		/// <param name="destination">The absolute URI validated by the link dialog.</param>
		/// <exception cref="InvalidOperationException">
		/// The destination is a relative URI.
		/// </exception>
		internal void SetLink (string text, Uri destination)
		{
			var command = EditCommands.SetLink (destination.AbsoluteUri, text);

			Run (() => view.Execute (command));
		}

		/// <summary>
		/// Unwraps the selected link, keeping its text.
		/// </summary>
		internal void RemoveLink ()
		{
			Run (() => view.Execute (EditCommands.RemoveLink));
		}

		/// <summary>
		/// Reads up to 32 characters before a collapsed caret in the same paragraph.
		/// </summary>
		/// <returns>The preceding text, or an empty string when the selection is not a caret in text.</returns>
		internal string GetTextBeforeCaret ()
		{
			return view.GetTextBeforeCaret (EmojiTextLength);
		}

		/// <summary>
		/// Replaces the text typed just before the caret when it still matches.
		/// </summary>
		/// <param name="expected">The text that must still immediately precede the caret, regardless of case.</param>
		/// <param name="replacement">The text to substitute, such as the selected emoji.</param>
		/// <returns>True if the text matched and was replaced, or false if the edit no longer applied.</returns>
		internal bool ReplaceBeforeCaret (string expected, string replacement)
		{
			return view.GetTextBeforeCaret (expected.Length).Equals (expected, StringComparison.OrdinalIgnoreCase) &&
				view.Execute (EditCommands.ReplaceBeforeCaret (expected.Length, replacement));
		}

		/// <summary>
		/// Gives keyboard focus to the document, keeping its selection.
		/// </summary>
		internal void FocusEditor ()
		{
			view.Focus ();
		}

		/// <summary>
		/// Lays out the document in pages for the print window.
		/// </summary>
		/// <remarks>
		/// Pictures shrink to the width of the paper. The document on the screen stays as it is.
		/// </remarks>
		/// <param name="options">The options from the print window.</param>
		/// <param name="cancellationToken">Cancels the layout. The result does not have any pages in this case.</param>
		/// <returns>A task yielding the pages, after a body that is still loading has arrived.</returns>
		internal async Task<PaginatedDocument> PaginateAsync (PrintOptions options, CancellationToken cancellationToken)
		{
			await pending;

			options.StyleSheet = "img{max-width:100%;object-fit:contain}";
			return await view.Paginate (options, cancellationToken);
		}

		/// <summary>
		/// Gets whether the user has selected a part of the document, which can be printed alone.
		/// </summary>
		/// <value>False if there is only a caret.</value>
		internal bool HasSelection {
			get { return view.HasSelection; }
		}

		/// <summary>
		/// Stops loading and editing. Owners call this when their window closes.
		/// </summary>
		/// <remarks>
		/// Closing discards queued edits and releases the editor's picture references. Capture the body first
		/// if it must be saved. Repeated calls have no effect.
		/// </remarks>
		internal void Close ()
		{
			closed = true;
			pictures.Clear ();
			embedded.Clear ();
		}

		static EditCommand CreateCommand (string name, object? value)
		{
			var text = Convert.ToString (value, CultureInfo.InvariantCulture) ?? string.Empty;

			return name switch {
				"bold" => EditCommands.ToggleBold,
				"italic" => EditCommands.ToggleItalic,
				"underline" => EditCommands.ToggleUnderline,
				"strikeThrough" => EditCommands.ToggleStrikeThrough,
				"subscript" => EditCommands.ToggleSubscript,
				"superscript" => EditCommands.ToggleSuperscript,
				"insertUnorderedList" => EditCommands.ToggleBulletedList,
				"insertOrderedList" => EditCommands.ToggleNumberedList,
				"indent" => EditCommands.Indent,
				"outdent" => EditCommands.Outdent,
				"justifyLeft" => EditCommands.SetAlignment (ParagraphAlignment.Left),
				"justifyCenter" => EditCommands.SetAlignment (ParagraphAlignment.Center),
				"justifyRight" => EditCommands.SetAlignment (ParagraphAlignment.Right),
				"justifyFull" => EditCommands.SetAlignment (ParagraphAlignment.Justify),
				"undo" => EditCommands.Undo,
				"redo" => EditCommands.Redo,
				"fontName" => EditCommands.SetFont (text),
				"fontSize" => EditCommands.SetFontSize (double.Parse (text, CultureInfo.InvariantCulture)),
				// Black is the color of text without any formatting.
				"foreColor" => EditCommands.SetTextColor (text == "inherit" ? DrawingColor.Black : ParseColor (text)),
				"hiliteColor" => EditCommands.SetHighlight (text == "transparent" ? null : ParseColor (text)),
				"lineHeight" => EditCommands.SetLineHeight (double.Parse (text, CultureInfo.InvariantCulture)),
				"direction" => EditCommands.SetDirection (text == "rtl" ? WritingDirection.RightToLeft : WritingDirection.LeftToRight),
				_ => throw new ArgumentException ($"Unknown editor command: {name}.", nameof (name))
			};
		}

		void ApplyStyle (string style)
		{
			bool quoted = view.State?.Paragraph.Quote == FormatState.On;

			switch (style) {
			case "Normal":
				if (quoted)
					view.Execute (EditCommands.ToggleQuote);
				view.Execute (EditCommands.SetParagraphStyle (ParagraphStyle.Normal));
				break;
			case "Heading 1":
				view.Execute (EditCommands.SetParagraphStyle (ParagraphStyle.Heading1));
				break;
			case "Heading 2":
				view.Execute (EditCommands.SetParagraphStyle (ParagraphStyle.Heading2));
				break;
			case "Heading 3":
				view.Execute (EditCommands.SetParagraphStyle (ParagraphStyle.Heading3));
				break;
			case "Quote":
				if (!quoted)
					view.Execute (EditCommands.ToggleQuote);
				break;
			case "Clear formatting":
				view.Execute (EditCommands.ClearFormat);
				break;
			}
		}

		static DrawingColor ParseColor (string text)
		{
			var color = Color.Parse (text);

			return DrawingColor.FromArgb (color.R, color.G, color.B);
		}

		/// <summary>
		/// Copies a picture that the user pasted or dropped, converting formats that mail readers may not show to PNG.
		/// </summary>
		static ComposerPicture ReadPicture (EmbeddedImage image)
		{
			using var source = new MemoryStream (image.Data.ToArray (), false);

			return image.MediaType switch {
				"image/png" or "image/jpeg" or "image/gif" => ComposerPicture.Read (Guid.NewGuid (), source, image.FileName),
				"image/svg+xml" => PictureConverter.ConvertDrawing (source, image.FileName),
				_ => PictureConverter.ConvertBitmap (source, image.FileName)
			};
		}

		/// <summary>
		/// Replaces images that the editor would have to download by their alternative text, as it cannot show them.
		/// </summary>
		static string WithoutRemotePictures (string html)
		{
			using var document = new HtmlParser ().ParseDocument (html);

			foreach (var image in document.QuerySelectorAll ("img").ToArray ()) {
				var src = image.GetAttribute ("src") ?? string.Empty;

				if (!src.StartsWith (PictureScheme, StringComparison.OrdinalIgnoreCase) && !src.StartsWith ("data:", StringComparison.OrdinalIgnoreCase))
					image.Replace (document.CreateTextNode (image.GetAttribute ("alt") ?? string.Empty));
			}

			return document.DocumentElement.OuterHtml;
		}

		void ApplyDefaults ()
		{
			var paper = Background is ISolidColorBrush brush ? brush.Color : ThemeColor ("ApplicationBackgroundBrush", Colors.White);

			// The message asks for a sans-serif font if this one is missing, and the editor should look the same.
			view.DefaultFontFamily = MailFontChoices.Families.Contains (DefaultFamily) ? DefaultFamily : "Arial";
			view.DefaultFontSize = DefaultPoints * 96 / 72;
			view.ColorScheme = ActualThemeVariant == ThemeVariant.Dark ? ColorScheme.Dark : ColorScheme.Light;
			view.DarkBackground = paper;
			view.DarkText = ThemeColor ("TextFillColorPrimaryBrush", Colors.White);
		}

		Color ThemeColor (string key, Color fallback)
		{
			return this.TryFindResource (key, ActualThemeVariant, out var value) ? value switch {
				ISolidColorBrush brush => brush.Color,
				Color plain => plain,
				_ => fallback
			} : fallback;
		}

		void Run (Action action)
		{
			Run (() => {
				action ();
				return Task.CompletedTask;
			});
		}

		/// <summary>
		/// Starts an operation now, or after the earlier ones if a body is still loading.
		/// </summary>
		void Run (Func<Task> operation)
		{
			if (!closed)
				pending = RunAfterAsync (pending, operation);
		}

		async Task RunAfterAsync (Task previous, Func<Task> operation)
		{
			await previous;

			if (!closed)
				await operation ();
		}

		async Task WaitAsync ()
		{
			await pending;

			if (closed)
				throw new OperationCanceledException ();
		}

		async Task LoadSignatureAsync (string markup)
		{
			bool changed = false;

			loadingSignature = true;
			signatureChanges = 0;

			try {
				changed = await view.SetSignature (markup, keepsChanges: true);
			} finally {
				loadingSignature = false;
			}

			// The user could have typed something in the meantime.
			if (signatureChanges > (changed ? 1 : 0))
				ContentChanged?.Invoke (this, EventArgs.Empty);
		}

		void OnContentChanged (object? sender, EventArgs e)
		{
			if (loadingSignature)
				signatureChanges++;
			else
				ContentChanged?.Invoke (this, EventArgs.Empty);
		}

		void OnStateChanged (object? sender, EventArgs e)
		{
			if (view.State is not { } state || closed)
				return;

			var (text, paragraph) = (state.Text, state.Paragraph);

			State = new HtmlEditorState (text.Bold == FormatState.On, text.Italic == FormatState.On, text.Underline == FormatState.On,
				text.StrikeThrough == FormatState.On, text.Subscript == FormatState.On, text.Superscript == FormatState.On,
				paragraph.BulletedList == FormatState.On, paragraph.NumberedList == FormatState.On,
				FamilyName (text), text.Size, text.Link != null, !view.HasSelection,
				paragraph.Alignment?.ToString ().ToLowerInvariant () ?? string.Empty, paragraph.Direction == WritingDirection.RightToLeft,
				text.Color is { } color ? $"#{color.R:x2}{color.G:x2}{color.B:x2}" : string.Empty);
			StateChanged?.Invoke (this, State);

			// Typing reports its text only after the layout, which can continue the suggestions.
			if (emojiText != null)
				Dispatcher.UIThread.Post (CheckEmojiQuery, DispatcherPriority.Background);
		}

		string? FamilyName (TextState text)
		{
			if (text.HasSeveralFonts)
				return null;

			return text.Font == null ? DefaultFamily : text.Font.Split (',')[0].Trim ().Trim ('"', '\'');
		}

		void OnTextTyped (object? sender, TextTypedEventArgs e)
		{
			var before = GetTextBeforeCaret ();

			if (!suggestEmoji || e.Text.Length != 1 || !char.IsAsciiLetter (e.Text[0]) || !before.Contains (':') ||
				view.CaretBounds is not { } caret || view.TranslatePoint (caret.Position, this) is not { } position) {
				CloseEmojiQuery ();
				return;
			}

			emojiText = before;
			EmojiQuery?.Invoke (this, new HtmlEmojiQueryEventArgs (before, new Rect (position, caret.Size)));
		}

		void CheckEmojiQuery ()
		{
			if (GetTextBeforeCaret () != emojiText)
				CloseEmojiQuery ();
		}

		void CloseEmojiQuery ()
		{
			if (emojiText == null)
				return;

			emojiText = null;
			EmojiClosed?.Invoke (this, EventArgs.Empty);
		}

		void OnViewKeyDown (object? sender, KeyEventArgs e)
		{
			if (this.GetPlatformSettings ()?.HotkeyConfiguration.Paste.Any (gesture => gesture.Matches (e)) != true)
				return;

			e.Handled = true;
			PasteRequested?.Invoke (this, EventArgs.Empty);
		}

		void OnMenuOpening (object? sender, MenuOpeningEventArgs e)
		{
			for (int i = 0; i < e.Items.Count; i++) {
				if (e.Items[i] is not MenuItem paste || !Equals (paste.Header, view.MenuLabels.Paste))
					continue;

				var item = new MenuItem { Header = paste.Header, InputGesture = paste.InputGesture };

				item.Click += (_, _) => PasteRequested?.Invoke (this, EventArgs.Empty);
				e.Items[i] = item;
			}
		}
	}
}
