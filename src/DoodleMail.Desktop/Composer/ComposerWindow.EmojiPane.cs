// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	internal partial class ComposerWindow
	{
		static EmojiEntry[]? emojiCatalog;
		bool emojiListLoaded;

		void OnToggleEmojiPane (object? sender, RoutedEventArgs e)
		{
			if (EmojiPane.IsVisible) {
				CloseEmojiPane ();
				return;
			}

			var folder = Path.Combine (AppContext.BaseDirectory, "Assets", "Emoji");

			try {
				EmojiPainter.Load (folder);
				emojiCatalog ??= EmojiEntry.LoadCatalog (folder, glyph => emojiAliases.FirstOrDefault (alias => alias.Glyph == glyph)?.Alias);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) {
				Status.Text = string.Format (Localization.Composer.CannotOpenEmojiPicker, ex.Message);
				return;
			}

			if (!emojiListLoaded) {
				emojiListLoaded = true;
				EmojiList.EmojiChosen += (_, entry) => InsertEmoji (entry.Glyph);
				EmojiList.SetCatalog (emojiCatalog);
			}

			BodyGrid.ColumnDefinitions[1].Width = new GridLength (1, GridUnitType.Star);
			EmojiPane.IsVisible = true;
			EmojiList.FocusSearch ();
		}

		void CloseEmojiPane ()
		{
			EmojiPane.IsVisible = false;
			BodyGrid.ColumnDefinitions[1].Width = new GridLength (0);
			FocusBody ();
		}
	}
}
