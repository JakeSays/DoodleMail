// SPDX-License-Identifier: GPL-3.0-only

using HyperText.Ui.Common.Menus;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Translates the context menus of the message viewer and the message editor.
	/// </summary>
	internal static class MessageMenuLabels
	{
		/// <summary>
		/// Replaces all English texts with those of the display language.
		/// </summary>
		/// <param name="labels">The texts of one viewer or editor.</param>
		internal static void Apply (MenuLabels labels)
		{
			labels.Cut = Localization.MessageMenu.Cut;
			labels.Copy = Localization.MessageMenu.Copy;
			labels.Paste = Localization.MessageMenu.Paste;
			labels.PasteAsPlainText = Localization.MessageMenu.PasteAsPlainText;
			labels.SelectAll = Localization.MessageMenu.SelectAll;
			labels.OpenLink = Localization.MessageMenu.OpenLink;
			labels.CopyLinkAddress = Localization.MessageMenu.CopyLinkAddress;
			labels.RemoveLink = Localization.MessageMenu.RemoveLink;
			labels.IgnoreWord = Localization.MessageMenu.IgnoreWord;
			labels.AddToDictionary = Localization.MessageMenu.AddToDictionary;
			labels.NoSuggestions = Localization.MessageMenu.NoSuggestions;
			labels.Table = Localization.MessageMenu.Table;
			labels.InsertRowAbove = Localization.MessageMenu.InsertRowAbove;
			labels.InsertRowBelow = Localization.MessageMenu.InsertRowBelow;
			labels.InsertColumnBefore = Localization.MessageMenu.InsertColumnBefore;
			labels.InsertColumnAfter = Localization.MessageMenu.InsertColumnAfter;
			labels.DeleteRows = Localization.MessageMenu.DeleteRows;
			labels.DeleteColumns = Localization.MessageMenu.DeleteColumns;
			labels.DeleteTable = Localization.MessageMenu.DeleteTable;
			labels.MergeCells = Localization.MessageMenu.MergeCells;
			labels.UnmergeCells = Localization.MessageMenu.UnmergeCells;
			labels.SplitIntoColumns = Localization.MessageMenu.SplitIntoColumns;
			labels.SplitIntoRows = Localization.MessageMenu.SplitIntoRows;
		}
	}
}
