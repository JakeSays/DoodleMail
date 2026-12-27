// SPDX-License-Identifier: GPL-3.0-only

using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Displays the effective search mode and lets the user override detection for the current input.
	/// </summary>
	internal partial class SearchModeButton : Button
	{
		sealed class ModePeer : ButtonAutomationPeer, IExpandCollapseProvider
		{
			readonly SearchModeButton button;

			/// <summary>
			/// Exposes the mode menu in addition to the standard button action.
			/// </summary>
			internal ModePeer (SearchModeButton button) : base (button)
			{
				this.button = button;
			}

			/// <summary>
			/// Gets whether the search mode menu is open.
			/// </summary>
			public ExpandCollapseState ExpandCollapseState => button.Flyout!.IsOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

			/// <summary>
			/// Gets whether expanding the button opens a menu.
			/// </summary>
			public bool ShowsMenu => true;

			/// <summary>
			/// Opens the mode menu for assistive technology.
			/// </summary>
			public void Expand () => button.OpenFlyout ();

			/// <summary>
			/// Closes the mode menu without changing the current selection.
			/// </summary>
			public void Collapse () => button.CloseFlyout ();
		}

		bool semantic;

		/// <summary>
		/// Creates the search mode menu and tracks its expanded state for screen readers.
		/// </summary>
		public SearchModeButton ()
		{
			InitializeComponent ();
			Chip.Classes.Set ("motion", SystemTheme.ClientAreaAnimation);
			Flyout!.Opened += (_, _) => NotifyExpanded (true);
			Flyout.Closed += (_, _) => NotifyExpanded (false);
		}

		/// <summary>
		/// Creates a button peer that exposes the menu's expand and collapse actions.
		/// </summary>
		protected override AutomationPeer OnCreateAutomationPeer () => new ModePeer (this);

		void NotifyExpanded (bool open)
		{
			ControlAutomationPeer.FromElement (this)?.RaisePropertyChangedEvent (ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
				open ? ExpandCollapseState.Collapsed : ExpandCollapseState.Expanded, open ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
		}

		/// <summary>
		/// Requests automatic detection (null), semantic search (true) or keyword search (false).
		/// </summary>
		internal event Action<bool?>? ModeSelected;

		void OnSelectMode (object? sender, RoutedEventArgs e)
		{
			ModeSelected?.Invoke (sender == Automatic ? null : sender == Semantic);
		}

		/// <summary>
		/// Updates the label and menu selection, announcing only a change in the effective mode.
		/// </summary>
		internal void ShowMode (SearchInputMode mode)
		{
			bool locked = mode.Override.HasValue;
			string name = mode.Semantic ? Localization.Folders.Semantic : Localization.Folders.Keyword;
			string shortcut = OperatingSystem.IsMacOS () ? "Cmd+Shift+S" : "Ctrl+Shift+S";
			string hint = mode.Semantic ? Localization.Folders.SemanticSearchFindsMessagesByMeaningProcessedOn :
				Localization.Folders.KeywordSearchSupportsOperatorsLikeFromAndSubject;

			Automatic.IsChecked = !locked;
			Semantic.IsChecked = mode.Override == true;
			Keyword.IsChecked = mode.Override == false;
			Label.Text = name;
			LockGlyph.IsVisible = locked;
			Chip.Classes.Set ("semantic", mode.Semantic);
			Chip.Classes.Set ("pill", mode.Semantic || locked);

			AutomationProperties.SetName (this, string.Format (locked ? Localization.Folders.ManualMode : Localization.Folders.AutomaticMode, name));
			ToolTip.SetTip (this, string.Format (locked ? Localization.Folders.ManualModeTip : Localization.Folders.AutomaticModeTip, hint, shortcut));

			if (semantic != mode.Semantic) {
				semantic = mode.Semantic;
				Announcement.Text = mode.Semantic ? Localization.Folders.SemanticAnnouncement : Localization.Folders.KeywordAnnouncement;
			}
		}

		/// <summary>
		/// Pulses the sparkle only during a semantic request, unless motion is disabled.
		/// </summary>
		internal void ShowLoading (bool loading)
		{
			bool motion = Chip.Classes.Contains ("motion");

			Chip.Classes.Set ("loading", loading && motion);
			Label.Text = loading && !motion ? Localization.Folders.Fetching : semantic ? Localization.Folders.Semantic : Localization.Folders.Keyword;
		}
	}
}
