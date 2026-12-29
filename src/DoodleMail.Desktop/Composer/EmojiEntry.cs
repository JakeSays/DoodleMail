// SPDX-License-Identifier: GPL-3.0-only

using System.IO;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes one Unicode emoji sequence or component offered by the composer picker.
	/// </summary>
	/// <param name="Group">The Unicode category containing the entry.</param>
	/// <param name="Subgroup">The more specific classification within the group.</param>
	/// <param name="Glyph">The complete Unicode sequence to insert, including any modifiers or joiners.</param>
	/// <param name="Name">The English name from the bundled Unicode catalog.</param>
	/// <param name="Alias">The matching composer shortcut, or null if none is defined.</param>
	internal sealed record EmojiEntry (string Group, string Subgroup, string Glyph, string Name, string? Alias)
	{
		readonly string searchText = $"{Name} {Subgroup} {Group} {Glyph} {Alias}";

		/// <summary>
		/// Checks whether each word occurs in the description of the emoji.
		/// </summary>
		/// <param name="words">Words or parts of words in any case, or the emoji itself.</param>
		/// <returns>True if all words match.</returns>
		internal bool Matches (string[] words)
		{
			return words.All (word => searchText.Contains (word, StringComparison.OrdinalIgnoreCase));
		}

		/// <summary>
		/// Reads the bundled Unicode catalog.
		/// </summary>
		/// <param name="folder">The directory containing <c>emoji-test.txt</c>.</param>
		/// <param name="findAlias">Finds the composer shortcut for a sequence.</param>
		/// <returns>All emoji in the order of the catalog, in which each group is contiguous.</returns>
		/// <exception cref="IOException">
		/// The catalog is missing or could not be read.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the catalog was denied.
		/// </exception>
		/// <exception cref="InvalidDataException">
		/// The catalog is empty or contains an invalid entry.
		/// </exception>
		internal static EmojiEntry[] LoadCatalog (string folder, Func<string, string?> findAlias)
		{
			var entries = new List<EmojiEntry> ();
			string group = "", subgroup = "";

			foreach (var line in File.ReadLines (Path.Combine (folder, "emoji-test.txt"))) {
				if (line.StartsWith ("# group: ", StringComparison.Ordinal)) {
					group = line[9..];
				} else if (line.StartsWith ("# subgroup: ", StringComparison.Ordinal)) {
					subgroup = line[12..];
				} else if (line.Length > 0 && line[0] != '#') {
					int separator = line.IndexOf (';');
					int comment = line.IndexOf ('#', separator + 1);

					if (separator < 0 || comment < 0 || group.Length == 0)
						throw new InvalidDataException ("Invalid Unicode emoji catalog entry.");

					if (line[(separator + 1)..comment].Trim () is not ("fully-qualified" or "component"))
						continue;

					// The comment contains the actual sequence, emoji version, and English name.
					var fields = line[(comment + 1)..].Trim ().Split (' ', 3, StringSplitOptions.RemoveEmptyEntries);

					if (fields.Length != 3)
						throw new InvalidDataException ("Missing Unicode emoji name.");

					entries.Add (new EmojiEntry (group, subgroup, fields[0], fields[2], findAlias (fields[0])));
				}
			}

			return entries.Count > 0 ? entries.ToArray () : throw new InvalidDataException ("Empty Unicode emoji catalog.");
		}
	}
}
