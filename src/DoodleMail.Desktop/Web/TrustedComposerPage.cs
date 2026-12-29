// SPDX-License-Identifier: GPL-3.0-only

using System.IO;

namespace DoodleMail.Desktop.Web {
	/// <summary>
	/// Packages the application's editor assets without exposing a file or network origin to the page.
	/// </summary>
	/// <remarks>
	/// Only the bundled template and script belong in this page. It receives the host
	/// message bridge and must use the script nonce of the view that will load it.
	/// </remarks>
	internal static class TrustedComposerPage
	{
		/// <summary>
		/// Builds the editor's empty document. Message content is inserted separately, after sanitization.
		/// </summary>
		/// <param name="nonce">Script nonce from the destination <see cref="HtmlView"/>.</param>
		/// <returns>The editor template with its styles, script and message bridge embedded.</returns>
		/// <exception cref="IOException">
		/// An editor asset is missing or could not be read.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to an editor asset was denied.
		/// </exception>
		internal static string Editor (string nonce)
		{
			var folder = Path.Combine (AppContext.BaseDirectory, "Assets", "Editor");

			return Build (folder, "editor", File.ReadAllText (Path.Combine (folder, "editor.css")), nonce);
		}

		static string Build (string folder, string name, string css, string nonce)
		{
			var template = File.ReadAllText (Path.Combine (folder, name + ".html"));
			var script = File.ReadAllText (Path.Combine (folder, name + ".js"));

			return template.Replace ("{{nonce}}", nonce)
				.Replace ("/* bridge */", HtmlView.BridgeScript)
				.Replace ("/* script */", script)
				.Replace ("/* styles */", css);
		}
	}
}
