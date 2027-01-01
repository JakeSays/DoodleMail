// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using HyperText.Painting.Loading;
using HyperText.Ui.Avalonia.Html;
using HyperText.Ui.Avalonia.Viewer;
using HyperText.Ui.Common.Html;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays the body of one message below its header.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The message keeps its own markup and style sheets. The viewer never runs scripts and never opens connections, so nothing
	/// has to be removed first. The body is as high as its content and only scrolls to the side, for messages that are too wide.
	/// </para>
	/// <para>
	/// Authored HTML keeps its colors in a dark theme. Only plain text follows the theme.
	/// </para>
	/// </remarks>
	internal sealed class MessageBodyView : Decorator
	{
		/// <summary>
		/// How long the previous message stays visible while the embedded pictures of the next one are prepared.
		/// </summary>
		static readonly TimeSpan PictureWait = TimeSpan.FromSeconds (2);

		readonly HtmlViewer viewer;
		readonly string markup;
		readonly AuthoredHtml? authored;
		readonly bool plainText;
		readonly MailTypography typography;
		bool retryPending;

		/// <summary>
		/// Creates the view. The message appears after <see cref="LoadAsync"/>.
		/// </summary>
		/// <param name="html">Authored HTML, or the fragment for a plain-text message.</param>
		/// <param name="plainText">Whether the reader created the markup from plain text.</param>
		/// <param name="pictures">Supplies the pictures and decides which remote ones are permitted.</param>
		/// <param name="typography">The reading font and the overrides for authored HTML.</param>
		/// <param name="authored">The bytes of authored HTML, which the viewer decodes itself, or null to use <paramref name="html"/>.</param>
		internal MessageBodyView (string html, bool plainText, MessagePictures pictures, MailTypography typography, AuthoredHtml? authored = null)
		{
			markup = plainText ? "<!doctype html><body>" + html : html;
			this.authored = authored;
			this.plainText = plainText;
			this.typography = typography;
			Pictures = pictures;

			// An image in place of the mouse pointer could mislead the user about where it points.
			viewer = new HtmlViewer { ResourceProvider = pictures, UseCustomCursors = false };

			MessageMenuLabels.Apply (viewer.MenuLabels);
			AutomationProperties.SetName (viewer, Localization.Reader.MessageContent);
			viewer.LinkActivated += (_, e) => {
				ShowLinkTip (null);

				if (ReaderLink.Destination (e.Uri) is { } destination)
					LinkActivated?.Invoke (destination);
			};
			viewer.PropertyChanged += (_, e) => {
				if (e.Property == HtmlControl.HoveredLinkProperty)
					ShowLinkTip (ReaderLink.Destination (viewer.HoveredLink));
				else if (e.Property == HtmlControl.IsLoadingResourcesProperty && retryPending && !viewer.IsLoadingResources)
					RetryPictures ();
			};

			Child = new ScrollViewer {
				Content = viewer,
				HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
				VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
				BringIntoViewOnFocusChange = false
			};
		}

		/// <summary>
		/// Raised when the user activates a link to a web page or a mail address.
		/// </summary>
		internal event Action<string>? LinkActivated;

		/// <summary>
		/// Gets the pictures of this message and their download permissions.
		/// </summary>
		/// <value>The object that also survives folding and reopening the message in its conversation.</value>
		internal MessagePictures Pictures { get; }

		/// <summary>
		/// Gets the control with the rendered message.
		/// </summary>
		/// <value>The viewer owned by this view.</value>
		internal HtmlViewer Viewer {
			get { return viewer; }
		}

		/// <summary>
		/// Prepares the message in the background and waits until its embedded pictures are visible.
		/// </summary>
		/// <remarks>
		/// The view must already be in a window with its final width. Otherwise the layout happens twice.
		/// </remarks>
		/// <returns>A task yielding false if the message took too long. After <see cref="Close"/>, the result has no meaning.</returns>
		internal async Task<bool> LoadAsync ()
		{
			var outcome = authored != null ? await viewer.Load (authored.Bytes, authored.Charset) : await viewer.Load (markup);

			if (outcome == LoadOutcome.TimedOut)
				return false;

			var ready = new TaskCompletionSource ();
			EventHandler<AvaloniaPropertyChangedEventArgs> report = (_, e) => {
				if (e.Property == HtmlControl.IsLoadingResourcesProperty && !viewer.IsLoadingResources)
					ready.TrySetResult ();
			};

			viewer.PropertyChanged += report;

			if (viewer.IsLoadingResources)
				await Task.WhenAny (ready.Task, Task.Delay (PictureWait));

			viewer.PropertyChanged -= report;
			return true;
		}

		/// <summary>
		/// Starts the automatic downloads from trusted hosts after the message has become visible.
		/// </summary>
		internal void StartPictures ()
		{
			if (Pictures.Start ())
				viewer.ReloadResources ();
		}

		/// <summary>
		/// Downloads all remote pictures, only for this message.
		/// </summary>
		internal void DownloadPictures ()
		{
			Pictures.Approve ();
			RetryPictures ();
		}

		/// <summary>
		/// Requests missing pictures after approval, waiting for any in-flight failures to be recorded first.
		/// </summary>
		internal void RetryPictures ()
		{
			retryPending = viewer.IsLoadingResources;

			if (!retryPending)
				viewer.ReloadResources ();
		}

		/// <summary>
		/// Applies the reading font, theme and magnification without loading the message again.
		/// </summary>
		/// <param name="dark">Whether plain text uses light letters on a dark background.</param>
		/// <param name="surface">The background of plain text in the dark theme.</param>
		/// <param name="zoom">The magnification, with 1 for the default size.</param>
		internal void ApplyAppearance (bool dark, Color surface, double zoom)
		{
			bool darkText = dark && plainText;

			viewer.ColorScheme = darkText ? ColorScheme.Dark : ColorScheme.Light;
			viewer.UserStyleSheet = CreateSheet (typography.ReaderCss (!plainText), darkText ? surface : null);
			viewer.Zoom = zoom;
		}

		/// <summary>
		/// Copies the selected part of the message for the quote of a reply.
		/// </summary>
		/// <returns>The markup with the formatting of the message, or null if nothing is selected.</returns>
		internal string? CopySelection ()
		{
			if (!viewer.HasSelection || viewer.Document is not { } document)
				return null;

			return SelectedMarkup.Read (document) ?? HtmlEditor.TextToHtml (viewer.SelectedText);
		}

		/// <summary>
		/// Creates the rules of the reader. They have less weight than those of the message, except for the font overrides.
		/// </summary>
		/// <param name="fontOverrides">Important font declarations from the preferences, or an empty string.</param>
		/// <param name="darkSurface">The background color for dark plain text, or null to keep the colors of the message.</param>
		/// <returns>The style sheet for the viewer.</returns>
		internal static string CreateSheet (string fontOverrides, Color? darkSurface)
		{
			var sheet = new StringBuilder ("body{font-family:'Segoe UI',sans-serif;overflow-wrap:break-word}pre{white-space:pre-wrap}" +
				"blockquote{margin:.25em 0;padding-inline-start:.65em;border-inline-start:3px solid #637b96}");

			if (fontOverrides.Length != 0)
				sheet.Append ("body,body *{").Append (fontOverrides).Append ('}');

			// Paper is always light.
			if (darkSurface is { } color) {
				sheet.Append ($"@media screen{{:root{{color-scheme:dark;background:#{color.R:x2}{color.G:x2}{color.B:x2};color:#fff}}")
					.Append ("a:any-link{color:#db97ff}}");
			}

			return sheet.ToString ();
		}

		/// <summary>
		/// Releases the message and cancels its downloads.
		/// </summary>
		internal void Close ()
		{
			retryPending = false;
			ShowLinkTip (null);
			viewer.Clear ();
		}

		void ShowLinkTip (string? destination)
		{
			ToolTip.SetIsOpen (viewer, false);
			ToolTip.SetTip (viewer, destination);

			if (destination != null)
				ToolTip.SetIsOpen (viewer, true);
		}
	}
}
