// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using Ganss.Xss;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Prepares a message for the web view that prints it.
	/// </summary>
	/// <remarks>
	/// Unlike the reader, a web view could run scripts and open connections. The markup is therefore sanitized,
	/// and it only contains pictures that the reader has already loaded.
	/// </remarks>
	internal static class PrintedMessage
	{
		static readonly HtmlSanitizer sanitizer = CreateSanitizer ();

		/// <summary>
		/// Creates the document with the message headers above the body.
		/// </summary>
		/// <param name="content">The message as the reader displays it.</param>
		/// <param name="pictures">The embedded pictures and the approved remote ones.</param>
		/// <param name="typography">The reading font and the overrides for authored HTML.</param>
		/// <param name="dark">True to select the dark theme for plain text on the screen. Paper is always light.</param>
		/// <returns>A complete document for <see cref="MessageReaderView.ShowPrintPreviewAsync"/>.</returns>
		internal static string Create (MessageContent content, MessagePictures pictures, MailTypography typography, bool dark)
		{
			var css = typography.ReaderCss (!content.IsPlainText);
			var images = new Dictionary<string, ReaderImage> ();
			var html = content.IsPlainText ? content.Html : Sanitize (content.Html, pictures, css, images);

			if (css.Length != 0)
				html = "<style>.mail-body,.mail-body *{" + css + "}</style><article class=\"mail-body\">" + html + "</article>";

			return ReaderDocument.Build (ReaderDocument.Body (html, content.IsPlainText, Headers (content)), images, content.IsPlainText, dark);
		}

		/// <summary>
		/// Removes everything from authored HTML that the reader does not display, such as scripts, style sheets and the data of pictures.
		/// </summary>
		/// <param name="html">The authored HTML of a message.</param>
		/// <returns>The markup of the body, in which pictures may still refer to other files.</returns>
		internal static string Sanitize (string html)
		{
			using var dom = sanitizer.SanitizeDom (html);

			return dom.Body!.InnerHtml;
		}

		static string Headers (MessageContent content)
		{
			var headers = "<h1>" + WebUtility.HtmlEncode (content.Headers.Subject) + "</h1>" +
				string.Concat (content.Headers.Details.Select (p => $"<div><b>{p.Label}:</b> {WebUtility.HtmlEncode (p.Value)}</div>"));

			foreach (var signature in content.Signatures)
				headers += "<div><b>OpenPGP:</b> " + WebUtility.HtmlEncode (signature.Summary) + "</div>";

			return headers;
		}

		static HtmlSanitizer CreateSanitizer ()
		{
			var result = new HtmlSanitizer ();

			result.AllowedTags.Clear ();
			result.AllowedTags.UnionWith ("a abbr address article aside b big blockquote br caption center cite code col colgroup dd del dfn div dl dt em figcaption figure font footer h1 h2 h3 h4 h5 h6 header hr i ins kbd li main mark nav ol p pre q s samp section small span strike strong sub sup table tbody td tfoot th thead time tr tt u ul var wbr".Split (' '));
			result.AllowedAttributes.Clear ();
			result.AllowedAttributes.UnionWith ("align bgcolor border cellpadding cellspacing color colspan dir face height lang rowspan size start style valign width".Split (' '));
			result.AllowedTags.Add ("img");
			result.AllowedAttributes.UnionWith (["src", "alt", "href"]);
			result.AllowedSchemes.Add ("cid");
			result.AllowedSchemes.Add ("mailto");

			return result;
		}

		static string Sanitize (string html, MessagePictures pictures, string css, Dictionary<string, ReaderImage> images)
		{
			using var dom = sanitizer.SanitizeDom (html);
			var keys = new Dictionary<ReaderImage, string> (ReferenceEqualityComparer.Instance);

			// An inline !important declaration takes precedence over the reader stylesheet.
			if (css.Length != 0) {
				foreach (var element in dom.QuerySelectorAll ("[style]")) {
					var style = element.GetAttribute ("style")!;

					if (style.Contains ('!'))
						element.SetAttribute ("style", style + ";" + css);
				}
			}

			foreach (var element in dom.QuerySelectorAll ("img[src]")) {
				if (pictures.Find (element.GetAttribute ("src")!) is not { } picture) {
					element.RemoveAttribute ("src");
					continue;
				}

				if (!keys.TryGetValue (picture, out var key)) {
					key = Guid.NewGuid ().ToString ("N");
					keys.Add (picture, key);
					images.Add (key, picture);
				}

				element.SetAttribute ("src", key);
			}

			return dom.Body!.InnerHtml;
		}
	}
}
