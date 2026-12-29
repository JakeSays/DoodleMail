// SPDX-License-Identifier: GPL-3.0-only

using System.IO;
using Avalonia.Media;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes one local assistant profile. Applications sharing a profile share a registration.
	/// </summary>
	/// <param name="Name">Assistant name shown in Settings.</param>
	/// <param name="Logo">Bundled provider logo name without the file extension.</param>
	/// <param name="Profile">User configuration file, or null for Claude's extension installer.</param>
	/// <param name="Detected">Whether a profile or launcher was found, not whether the app is running.</param>
	/// <param name="Download">Publisher's installation page.</param>
	internal sealed record AgentClient (string Name, string Logo, string? Profile, bool Detected, string Download)
	{
		/// <summary>
		/// Gets the other applications or editions that share this profile.
		/// </summary>
		public string? Details { get; init; }

		/// <summary>
		/// Gets the assistant's shared logo when Settings displays this entry.
		/// </summary>
		public IImage Icon => ProviderLogos.Get (Logo);

		/// <summary>
		/// Identifies all applications affected by a profile change in the confirmation dialog.
		/// </summary>
		public override string ToString () => Details == null ? Name : $"{Name} ({Details})";

		/// <summary>
		/// Offers to enable local requests and open setup, never to register an app or grant access.
		/// </summary>
		internal static WelcomeFeature CreateOffer ()
		{
			return new WelcomeFeature ("agentAccess", Localization.Agents.FindEmailWithYourAIAssistant,
				Localization.Agents.AskAnAssistantOnThisComputerToFind,
				Localization.Agents.AllowLocalAppsToRequestAccessAndOpen,
				Localization.Agents.AnyLocalAppCanAskWhileDoodleMail,
				"agentAccess", () => false, null, (edit, _) => edit.Set ("agentAccess", true)) {
				Available = () => File.Exists (Bridge) && Discover ().Any (client => client.Detected)
			};
		}

		/// <summary>
		/// Gets the local stdio executable shipped beside the desktop app.
		/// </summary>
		internal static string Bridge => Component (OperatingSystem.IsWindows () ? "DoodleMail.Mcp.exe" : "DoodleMail.Mcp");

		/// <summary>
		/// Gets the Windows extension that Claude Desktop installs and manages.
		/// </summary>
		internal static string Bundle => Component ("DoodleMail.mcpb");

		static string Component (string file)
		{
			var directory = new DirectoryInfo (AppContext.BaseDirectory);
			var path = Path.Combine (directory.FullName, file);

			// A solution build puts the two applications in sibling project outputs.
			if (!File.Exists (path) && directory.Parent?.Parent is { Name: "bin", Parent.Name: "DoodleMail.Desktop" } bin &&
				bin.Parent?.Parent is { Name: "src", Parent: { } root } source && File.Exists (Path.Combine (root.FullName, "DoodleMail.slnx"))) {
				var sibling = Path.Combine (source.FullName, "DoodleMail.Mcp", "bin", directory.Parent.Name, directory.Name, file);

				if (File.Exists (sibling))
					return sibling;

				return Path.Combine (root.FullName, "artifacts", OperatingSystem.IsWindows () ? "win-x64" : "linux-x64", file);
			}

			return path;
		}

		static bool HasLauncher (string name)
		{
			var search = Environment.GetEnvironmentVariable ("PATH") ?? "";

			foreach (var directory in search.Split (Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) {
				if (!Path.IsPathFullyQualified (directory))
					continue;

				var path = Path.Combine (directory, name);
				if (OperatingSystem.IsWindows () ? File.Exists (path + ".exe") || File.Exists (path + ".cmd") : File.Exists (path))
					return true;
			}

			return false;
		}

		static string ProfileDirectory (string variable, string fallback)
		{
			var value = Environment.GetEnvironmentVariable (variable);

			return string.IsNullOrEmpty (value) ? fallback : value;
		}

		/// <summary>
		/// Finds user profiles in display order without starting applications, reading their contents or creating directories.
		/// </summary>
		internal static IEnumerable<AgentClient> Discover ()
		{
			var home = Environment.GetFolderPath (Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
			var config = Environment.GetFolderPath (Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
			var claude = Path.Combine (ProfileDirectory ("CLAUDE_CONFIG_DIR", home), ".claude.json");
			var launcher = Path.Combine (home, ".local", "bin", OperatingSystem.IsWindows () ? "claude.exe" : "claude");
			var copilot = ProfileDirectory ("COPILOT_HOME", Path.Combine (home, ".copilot"));
			var codex = ProfileDirectory ("CODEX_HOME", Path.Combine (home, ".codex"));
			var google = Path.Combine (home, ".gemini", "config");

			yield return new AgentClient ("GitHub Copilot", "githubcopilot", Path.Combine (copilot, "mcp-config.json"),
				Directory.Exists (copilot) || Directory.Exists (Path.Combine (config, "Code", "User")) || HasLauncher ("copilot") || HasLauncher ("code"),
				"https://github.com/features/copilot") { Details = Localization.Agents.DesktopCLIAndVSCode };

			yield return new AgentClient ("ChatGPT Desktop", "openai", Path.Combine (codex, "config.toml"),
				Directory.Exists (codex) || HasLauncher ("codex"), "https://chatgpt.com/codex") { Details = Localization.Agents.SharedWithOpenAICodex };

			if (OperatingSystem.IsWindows ()) {
				var local = Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData);

				yield return new AgentClient ("Claude Desktop", "claude", null,
					Directory.Exists (Path.Combine (config, "Claude")) || File.Exists (Path.Combine (local, "AnthropicClaude", "claude.exe")),
					"https://claude.ai/download");
			}

			yield return new AgentClient ("Claude Code", "claude", claude,
				File.Exists (claude) || File.Exists (launcher) || HasLauncher ("claude"),
				"https://code.claude.com/docs/en/quickstart") { Details = Localization.Agents.AllYourProjects };

			yield return new AgentClient ("Google Antigravity", "antigravity", Path.Combine (google, "mcp_config.json"),
				File.Exists (Path.Combine (google, "mcp_config.json")) || Directory.Exists (Path.Combine (config, "Antigravity")) ||
				Directory.Exists (Path.Combine (home, ".gemini", "antigravity")) || HasLauncher ("agy"), "https://antigravity.google/download/");
		}
	}
}
