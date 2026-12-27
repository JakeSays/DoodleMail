// SPDX-License-Identifier: GPL-3.0-only

using System.IO;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes one local assistant profile. Applications sharing a profile share a registration.
	/// </summary>
	/// <param name="Name">Applications affected by a change.</param>
	/// <param name="Profile">User configuration file, or null for Claude's extension installer.</param>
	/// <param name="Detected">Whether a profile or launcher was found, not whether the app is running.</param>
	/// <param name="Download">Publisher's installation page.</param>
	internal sealed record AgentClient (string Name, string? Profile, bool Detected, string Download)
	{
		/// <summary>
		/// Offers to enable local requests and open setup, never to register an app or grant access.
		/// </summary>
		internal static WelcomeFeature CreateOffer ()
		{
			return new WelcomeFeature ("agentAccess", "Find email with your AI assistant",
				"Ask an assistant on this computer to find a message or summarize a conversation.",
				"Allow local apps to request access and open setup",
				"Any local app can ask while Doodle Mail is running. You choose which accounts and read-only actions to approve. " +
				"An assistant may send results to its AI provider. No app is connected automatically.\n\n" +
				"You can change this in Settings > AI > Agent access.",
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
		/// Finds user profiles without starting applications, reading their contents or creating directories.
		/// </summary>
		internal static IEnumerable<AgentClient> Discover ()
		{
			var home = Environment.GetFolderPath (Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
			var config = Environment.GetFolderPath (Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
			var copilot = ProfileDirectory ("COPILOT_HOME", Path.Combine (home, ".copilot"));
			var codex = ProfileDirectory ("CODEX_HOME", Path.Combine (home, ".codex"));
			var google = Path.Combine (home, ".gemini", "config");

			if (OperatingSystem.IsWindows ()) {
				var local = Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData);

				yield return new AgentClient ("Claude Desktop", null,
					Directory.Exists (Path.Combine (config, "Claude")) || File.Exists (Path.Combine (local, "AnthropicClaude", "claude.exe")),
					"https://claude.ai/download");
			}

			yield return new AgentClient ("GitHub Copilot (Desktop, CLI and VS Code)", Path.Combine (copilot, "mcp-config.json"),
				Directory.Exists (copilot) || Directory.Exists (Path.Combine (config, "Code", "User")) || HasLauncher ("copilot") || HasLauncher ("code"),
				"https://github.com/features/copilot");

			yield return new AgentClient ("ChatGPT Desktop and OpenAI Codex", Path.Combine (codex, "config.toml"),
				Directory.Exists (codex) || HasLauncher ("codex"), "https://chatgpt.com/codex");

			yield return new AgentClient ("Google Antigravity", Path.Combine (google, "mcp_config.json"),
				File.Exists (Path.Combine (google, "mcp_config.json")) || Directory.Exists (Path.Combine (config, "Antigravity")) ||
				Directory.Exists (Path.Combine (home, ".gemini", "antigravity")) || HasLauncher ("agy"), "https://antigravity.google/download/");
		}
	}
}
