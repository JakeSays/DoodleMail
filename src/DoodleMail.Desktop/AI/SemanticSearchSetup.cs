// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Connects the optional MiniLM download to existing and future account indexing choices.
	/// </summary>
	internal sealed class SemanticSearchSetup
	{
		readonly Func<Guid?, SemanticIndex> indexFor;
		readonly string modelPath;

		/// <summary>
		/// Uses the profile's model file and index locations. A null account selects Local Folders.
		/// </summary>
		internal SemanticSearchSetup (string modelPath, Func<Guid?, SemanticIndex> indexFor)
		{
			this.modelPath = modelPath;
			this.indexFor = indexFor;
		}

		/// <summary>
		/// Creates the one-time offer for profiles without an installed model or saved search choice.
		/// </summary>
		internal WelcomeFeature CreateOffer ()
		{
			return new WelcomeFeature ("semanticSearch", "Find messages by meaning",
				"Try a search like \"the email about getting the roof repaired\" even if you don't remember the exact words.",
				$"Enable semantic search ({SemanticModel.PackageSize / 1_000_000:N0} MB download)",
				"Doodle Mail downloads MiniLM from Hugging Face. Searches run on this computer without sending your mail to an AI service.\n\n" +
				"Doodle Mail will index Local Folders, your current accounts and any accounts you add later. " +
				"Indexing runs in the background. Saved indexes can reveal private topics.\n\n" +
				"You can change these choices in Settings > Mail > Search.",
				"searchByMeaning", () => File.Exists (modelPath), InstallAsync, Enable, AccountAdded);
		}

		async Task InstallAsync (Preferences preferences, IProgress<int> progress, CancellationToken cancellationToken)
		{
			// Legacy profiles treat a model without a preference as enabled. Publish the opt-out first.
			preferences.PrepareSemanticModelDownload ();

			try {
				await Task.Run (() => SemanticModel.InstallAsync (modelPath, progress, cancellationToken), cancellationToken);
			} catch (Exception ex) when (SemanticModel.IsRuntimeError (ex)) {
				throw new IOException ("Cannot run MiniLM on this computer. " + ex.Message, ex);
			}
		}

		void Enable (Preferences edit, IReadOnlyList<MailAccount> accounts)
		{
			EnableIndex (null);

			foreach (var account in accounts) {
				if (account.Provider != MailHost.Pop3)
					EnableIndex (account.Id);
			}

			edit.IndexNewAccounts = true;
			edit.SetSearchByMeaning (true);
		}

		bool AccountAdded (Preferences preferences, MailAccount account)
		{
			if (account.Provider == MailHost.Pop3 || !preferences.IndexNewAccounts || !preferences.CanSearchByMeaning (File.Exists (modelPath)))
				return false;

			EnableIndex (account.Id);
			return true;
		}

		void EnableIndex (Guid? account)
		{
			var index = indexFor (account);

			// A legacy summary-only index is an existing choice, not a new account.
			if (!index.Enabled)
				index.Storage = SemanticStorage.Passages;
		}
	}
}
