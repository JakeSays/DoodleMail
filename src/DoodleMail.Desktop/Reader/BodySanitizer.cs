// SPDX-License-Identifier: GPL-3.0-only

using Ganss.Xss;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Reduces authored HTML to its visible content for other parts of the application.
	/// </summary>
	/// <remarks>
	/// The reader does not need this, because its viewer neither runs scripts nor opens connections.
	/// </remarks>
	internal static class BodySanitizer
	{
		static readonly HtmlSanitizer sanitizer = CreateSanitizer ();

		/// <summary>
		/// Removes everything that is not content, such as scripts, style sheets and the data of pictures.
		/// </summary>
		/// <param name="html">The authored HTML of a message.</param>
		/// <returns>The markup of the body.</returns>
		internal static string Sanitize (string html)
		{
			using var dom = sanitizer.SanitizeDom (html);

			return dom.Body!.InnerHtml;
		}

		static HtmlSanitizer CreateSanitizer ()
		{
			var result = new HtmlSanitizer ();

			result.AllowedTags.Clear ();
			result.AllowedTags.UnionWith ("a abbr address article aside b big blockquote br caption center cite code col colgroup dd del dfn div dl dt em figcaption figure font footer h1 h2 h3 h4 h5 h6 header hr i img ins kbd li main mark nav ol p pre q s samp section small span strike strong sub sup table tbody td tfoot th thead time tr tt u ul var wbr".Split (' '));
			result.AllowedAttributes.Clear ();
			result.AllowedAttributes.UnionWith (["alt", "href"]);
			result.AllowedSchemes.Add ("mailto");

			return result;
		}
	}
}
