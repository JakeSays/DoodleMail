// SPDX-License-Identifier: GPL-3.0-only

using HyperText.Dom;
using HyperText.Parsing;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Extracts the selected part of a displayed message, so that a reply can quote it with its formatting.
	/// </summary>
	internal static class SelectedMarkup
	{
		/// <summary>
		/// Copies the message without everything before and after the selection.
		/// </summary>
		/// <remarks>
		/// The copy keeps the style sheets and the elements around the selection. It does not contain the rules of the reader,
		/// such as the reading font or the colors of the dark theme.
		/// </remarks>
		/// <param name="document">The document of the viewer, which stays unchanged.</param>
		/// <returns>The markup of a complete document, or null if nothing is selected or the selection is not in the document itself.</returns>
		internal static string? Read (Document document)
		{
			if (document.Selection.RangeCount == 0 || document.Selection.IsCollapsed)
				return null;

			var range = document.Selection.GetRangeAt (0);
			var copy = (Document) document.Clone (true);

			if (FindCopy (range.Start, copy) is not { } start || FindCopy (range.End, copy) is not { } end || copy.Body is not { } body)
				return null;

			if (!body.Contains (start.Node) || !body.Contains (end.Node))
				return null;

			// Removing the end first keeps the start at its place.
			using (var after = copy.CreateRange ()) {
				after.SetStart (end.Node, end.Offset);
				after.SetEnd (body, body.GetLength ());
				after.DeleteContents ();
			}

			using (var before = copy.CreateRange ()) {
				before.SetStart (body, 0);
				before.SetEnd (start.Node, start.Offset);
				before.DeleteContents ();
			}

			return copy.InnerHtml;
		}

		/// <summary>
		/// Finds the same position in a copy of the document.
		/// </summary>
		static DomPosition? FindCopy (DomPosition position, Document copy)
		{
			var path = new Stack<int> ();
			var node = position.Node;

			for (; node.Parent != null; node = node.Parent)
				path.Push (node.GetIndex ());

			// A shadow tree is not among the children of its element.
			if (node is not Document)
				return null;

			Node? target = copy;

			while (target != null && path.TryPop (out int index)) {
				target = target.FirstChild;

				for (; target != null && index > 0; index--)
					target = target.NextSibling;
			}

			return target == null ? null : DomPosition.Create (target, position.Offset);
		}
	}
}
