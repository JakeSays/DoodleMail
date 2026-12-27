// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using AngleSharp.Html.Parser;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Builds the document from which the web view prints a message or draft.
	/// </summary>
	/// <remarks>
	/// The body is inside a scriptless, sandboxed frame. The reader itself does not use this document.
	/// </remarks>
	internal static class ReaderDocument
	{
		const string Policy = "default-src 'none'; script-src 'none'; img-src data:; style-src 'unsafe-inline'; frame-src 'none'; base-uri 'none'; form-action 'none'";

		/// <summary>
		/// Wraps prepared message markup in the body styles for printing.
		/// </summary>
		/// <remarks>
		/// Both markup arguments are inserted verbatim. Sanitize authored HTML and encode header
		/// values before calling this method.
		/// </remarks>
		/// <param name="markup">Prepared markup for the message body.</param>
		/// <param name="plainText">True to include the reader's dark screen colors for converted plain text.</param>
		/// <param name="printHeaders">Header markup hidden on screen, or null to omit the print header.</param>
		/// <returns>Styled HTML ready for the frame builder.</returns>
		internal static string Body (string markup, bool plainText, string? printHeaders = null)
		{
			// Chromium has no per-browser preferred color scheme, so dark plain text uses a root class.
			var screenColors = plainText ? "@media screen and (forced-colors:none){" +
				":root.doodlemail-dark{color-scheme:dark;background:#292929;color:#fff}.doodlemail-dark a:any-link{color:#db97ff}}" : "";

			return "<!doctype html><meta charset=utf-8><style>body{font:1rem 'Segoe UI',sans-serif;overflow-wrap:anywhere}pre{white-space:pre-wrap}" +
				"blockquote{margin:.25em 0;padding-inline-start:.65em;border-inline-start:3px solid #637b96}" +
				screenColors + "@media screen{#doodlemail-print-headers{display:none}}</style>" +
				(printHeaders == null ? "" : "<header id=\"doodlemail-print-headers\">" + printHeaders + "</header>") + markup;
		}

		/// <summary>
		/// Suppresses browser menus, drag-out, drop navigation and form submission in the print preview.
		/// </summary>
		/// <remarks>
		/// Events in the frame do not bubble through the outer document. Install listeners from the trusted host
		/// on both documents without enabling scripts in the frame.
		/// </remarks>
		internal const string RestrictInteraction = """
			const inner = document.getElementById('message')?.contentDocument;
			if (!inner?.body || inner.URL !== 'about:srcdoc') return false;
			const cancel = event => event.preventDefault();
			for (const target of [document, inner])
				for (const type of ['contextmenu','dragstart','dragenter','dragover','drop','submit'])
					target.addEventListener(type, cancel, true);
			return true;
			""";

		/// <summary>
		/// Measures the whole frame at its print width, including headers normally hidden on screen.
		/// </summary>
		internal const string PreparePrint = """
			const frame = document.getElementById('message');
			if (!frame?.contentDocument?.body) return false;
			const measure = () => {
				const root = frame.contentDocument.documentElement;
				const headers = frame.contentDocument.getElementById('doodlemail-print-headers');
				if (headers) headers.style.display = 'block';
				frame.style.width = 'var(--print-width)';
				frame.style.height = '1px';
				frame.getBoundingClientRect();
				frame.style.setProperty('--print-height', root.scrollHeight + 'px');
				frame.style.removeProperty('width');
				frame.style.removeProperty('height');
				if (headers) headers.style.removeProperty('display');
			};
			window.onbeforeprint = measure;
			measure();
			return true;
			""";

		/// <summary>
		/// Wraps prepared markup in an isolated frame, substituting only available in-memory raster images.
		/// </summary>
		/// <remarks>
		/// The input is sanitized markup or the output of the editor, not raw authored HTML. The parser runs without a loader;
		/// neither an image key nor a link is resolved against a filesystem or network location.
		/// Same-origin access permits trusted host code to measure the frame; the frame cannot run scripts.
		/// </remarks>
		/// <param name="html">Styled, prepared message body with image keys.</param>
		/// <param name="images">Available embedded or downloaded images indexed by document key.</param>
		/// <param name="plainText">True to set the frame's color scheme for converted plain text.</param>
		/// <param name="dark">True to select the dark reader theme.</param>
		/// <returns>A complete HTML document containing the isolated message frame.</returns>
		internal static string Build (string html, IReadOnlyDictionary<string, ReaderImage> images, bool plainText, bool dark)
		{
			using var document = new HtmlParser ().ParseDocument (html);

			foreach (var element in document.QuerySelectorAll ("img")) {
				string? key = element.GetAttribute ("src");

				element.RemoveAttribute ("srcset");

				if (key != null && (Guid.TryParseExact (key, "N", out _) || key.StartsWith ("cid:", StringComparison.OrdinalIgnoreCase)) &&
					images.TryGetValue (key, out var image) &&
					image.MimeType is "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" or "image/avif") {
					element.SetAttribute ("src", $"data:{image.MimeType};base64,{Convert.ToBase64String (image.Bytes)}");
				} else {
					element.RemoveAttribute ("src");
				}
			}

			// Plain-text conversion can produce links too. The sandbox alone permits navigation of the frame itself.
			foreach (var element in document.QuerySelectorAll ("[href], [download], [ping]")) {
				element.RemoveAttribute ("href");
				element.RemoveAttribute ("download");
				element.RemoveAttribute ("ping");
			}

			foreach (var element in document.QuerySelectorAll ("meta[http-equiv], link, base"))
				element.Remove ();

			string scheme = plainText ? $"<meta name=\"color-scheme\" content=\"{(dark ? "dark" : "light")}\">" : "";
			string inner = "<!doctype html><html" + (plainText && dark ? " class=\"doodlemail-dark\"" : "") + "><head><meta charset=utf-8>" +
				"<meta http-equiv=\"Content-Security-Policy\" content=\"" + Policy + "\">" + scheme +
				"<style>:root{scrollbar-width:thin}</style>" + document.Head!.InnerHtml + "</head><body>" + document.Body!.InnerHtml + "</body></html>";

			// A fixed print measure lets the host calculate the complete wrapped height independently of the preview window.
			return "<!doctype html><html><head><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'none'; " +
				"frame-src about: 'self'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'\">" +
				"<style>:root{--print-width:170mm}html,body{height:100%;margin:0}iframe{display:block;width:100%;height:100%;border:0}" +
				"@media screen{body>.message-body{height:100%}}" +
				"@page{margin:0;padding:12mm}" +
				"@media print{html,body{height:auto}iframe{width:var(--print-width);height:var(--print-height)}}</style></head><body>" +
				"<div class=\"message-body\"><iframe id=\"message\" title=\"Message content\" sandbox=\"allow-same-origin\" referrerpolicy=\"no-referrer\" srcdoc=\"" +
				WebUtility.HtmlEncode (inner) + "\"></iframe></div></body></html>";
		}
	}
}
