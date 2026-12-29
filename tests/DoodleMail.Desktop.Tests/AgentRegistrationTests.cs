// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class AgentRegistrationTests
	{
		string directory = null!;
		string bridge = null!;

		[SetUp]
		public void SetUp ()
		{
			directory = Directory.CreateTempSubdirectory ().FullName;
			bridge = Path.Combine (directory, "Doodle Mail", Path.GetFileName (AgentClient.Bridge));
			Directory.CreateDirectory (Path.GetDirectoryName (bridge)!);
			File.WriteAllText (bridge, "");
		}

		[TearDown]
		public void TearDown ()
		{
			Directory.Delete (directory, true);
		}

		static void Click (Button button)
		{
			button.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
		}

		static async Task ConfirmAsync (Window owner, AgentSetup setup, bool yes)
		{
			var buttons = owner.OwnedWindows.Single ().GetLogicalDescendants ().OfType<Button> ();
			var ready = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);

			setup.PropertyChanged += (_, e) => {
				if (e.Property == Control.IsEnabledProperty && setup.IsEnabled)
					ready.TrySetResult ();
			};
			Click (buttons.Single (button => button.Content as string == (yes ? "_Yes" : "_No")));
			await ready.Task.WaitAsync (TimeSpan.FromSeconds (5));
			owner.UpdateLayout ();
		}

		static IEnumerable<Button> Actions (AgentSetup setup, AgentClient client)
		{
			return setup.Clients.GetVisualDescendants ().OfType<Button> ()
				.Where (button => button.IsVisible && button.DataContext is AgentSetup.AssistantRow row && row.Client == client);
		}

		/// <summary>
		/// Claude Code uses its own user profile, not the Claude Desktop extension or a project file.
		/// </summary>
		[Test, NonParallelizable]
		public void ClaudeCodeUsesTheSelectedConfigDirectory ()
		{
			var previous = Environment.GetEnvironmentVariable ("CLAUDE_CONFIG_DIR");
			var home = Environment.GetFolderPath (Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
			var profile = Path.Combine (directory, ".claude.json");

			try {
				Environment.SetEnvironmentVariable ("CLAUDE_CONFIG_DIR", null);
				Assert.That (AgentClient.Discover ().Single (client => client.Name == "Claude Code").Profile,
					Is.EqualTo (Path.Combine (home, ".claude.json")));

				Environment.SetEnvironmentVariable ("CLAUDE_CONFIG_DIR", directory);
				File.WriteAllText (profile, "{}");
				var clients = AgentClient.Discover ().ToArray ();
				var code = clients.Single (client => client.Name == "Claude Code");

				Assert.That (code.Profile, Is.EqualTo (profile));
				Assert.That (code.Detected, Is.True);
				Assert.That (File.ReadAllText (profile), Is.EqualTo ("{}"));
				if (OperatingSystem.IsWindows ())
					Assert.That (clients.Single (client => client.Name == "Claude Desktop").Profile, Is.Null);
			} finally {
				Environment.SetEnvironmentVariable ("CLAUDE_CONFIG_DIR", previous);
			}
		}

		/// <summary>
		/// Detection changes the action, not the position, even when only Claude Code is installed.
		/// </summary>
		[AvaloniaTest]
		public async Task ListKeepsAssistantOrderRegardlessOfDetection ()
		{
			var clients = AgentClient.Discover ().Select (client => client with {
				Profile = Path.Combine (directory, client.Name + ".json"), Detected = client.Name == "Claude Code"
			}).ToArray ();
			var setup = new AgentSetup (bridge, () => clients);
			var owner = new Window { Content = setup, Width = 520, Height = 600 };

			try {
				owner.Show ();
				await setup.RefreshAsync ();
				owner.UpdateLayout ();

				var visuals = setup.Clients.GetVisualDescendants ();
				string[] expected = OperatingSystem.IsWindows () ?
					["GitHub Copilot", "ChatGPT Desktop", "Claude Desktop", "Claude Code", "Google Antigravity"] :
					["GitHub Copilot", "ChatGPT Desktop", "Claude Code", "Google Antigravity"];

				Assert.That (setup.Clients.Items.Cast<AgentSetup.AssistantRow> ().Select (row => row.Client.Name), Is.EqualTo (expected));
				Assert.That (visuals.OfType<Image> ().Select (image => image.Source), Is.EqualTo (clients.Select (client => client.Icon)));
				Assert.That (clients.DistinctBy (client => client.Logo).Select (client => client.Icon), Is.Unique);
				foreach (var client in clients) {
					var name = visuals.OfType<TextBlock> ().Single (label => label.Text == client.Name);
					var action = Actions (setup, client).Single ();

					Assert.That (action.Content, Is.EqualTo (client.Detected ? "Connect" : "Get app"));
					Assert.That (action.TranslatePoint (default, name)?.X, Is.GreaterThanOrEqualTo (name.Bounds.Width));
				}

				setup.Width = 235;
				owner.UpdateLayout ();

				var first = visuals.OfType<TextBlock> ().Single (label => label.Text == clients[0].Name);
				var button = Actions (setup, clients[0]).Single ();

				Assert.That (setup.Clients.Bounds.Width, Is.LessThanOrEqualTo (235));
				Assert.That (button.TranslatePoint (default, first)?.Y, Is.GreaterThanOrEqualTo (first.Bounds.Height));
			} finally {
				owner.Close ();
			}
		}

		[AvaloniaTest]
		public async Task RowActionsRequireConfirmationAndOnlyChangeTheirOwnProfile ()
		{
			var path = Path.Combine (directory, "mcp-config.json");
			var client = new AgentClient ("Assistant", "other", path, true, "https://example.org");
			var other = client with { Name = "Other", Profile = Path.Combine (directory, "config.toml") };
			var setup = new AgentSetup (bridge, () => [other, client]);
			var owner = new Window { Content = setup };

			try {
				new AgentRegistration (other.Profile, bridge).Save (false);
				owner.Show ();
				await setup.RefreshAsync ();
				owner.UpdateLayout ();
				Assert.That (Actions (setup, other).Single ().Content, Is.EqualTo ("Remove"));
				Click (Actions (setup, client).Single ());
				Assert.That (File.Exists (path), Is.False);
				await ConfirmAsync (owner, setup, false);
				Assert.That (File.Exists (path), Is.False);

				Click (Actions (setup, client).Single ());
				await ConfirmAsync (owner, setup, true);
				Assert.That (new AgentRegistration (path, bridge).Configured, Is.True);
				Assert.That (Actions (setup, client).Single ().Content, Is.EqualTo ("Remove"));

				Click (Actions (setup, client).Single ());
				Assert.That (new AgentRegistration (path, bridge).Configured, Is.True);
				await ConfirmAsync (owner, setup, true);
				Assert.That (new AgentRegistration (path, bridge).Configured, Is.False);
				Assert.That (Actions (setup, client).Single ().Content, Is.EqualTo ("Connect"));
				Assert.That (new AgentRegistration (other.Profile, bridge).Configured, Is.True);
			} finally {
				owner.Close ();
			}
		}

		[AvaloniaTest]
		public async Task RefreshOffersRepairOnlyForStaleProfilesAndIsolatesErrors ()
		{
			var path = Path.Combine (directory, "mcp-config.json");
			var old = Path.Combine (directory, Path.GetFileName (bridge));
			var client = new AgentClient ("Assistant", "other", path, true, "https://example.org");
			var broken = client with { Name = "Broken", Profile = Path.Combine (directory, "broken.json") };
			var setup = new AgentSetup (bridge, () => [broken, client]);
			var owner = new Window { Content = setup };

			try {
				File.WriteAllText (broken.Profile, "{");
				owner.Show ();
				await setup.RefreshAsync ();
				owner.UpdateLayout ();
				Assert.That (Actions (setup, broken), Is.Empty);
				Assert.That (Actions (setup, client).Single ().Content, Is.EqualTo ("Connect"));

				File.Copy (bridge, old);
				new AgentRegistration (path, old).Save (false);
				await setup.RefreshAsync ();
				owner.UpdateLayout ();
				Assert.That (Actions (setup, client).Select (button => button.Content), Is.EquivalentTo (new[] { "Repair", "Remove" }));
				Click (Actions (setup, client).Single (button => button.Content as string == "Repair"));
				await ConfirmAsync (owner, setup, true);
				Assert.That (Actions (setup, client).Single ().Content, Is.EqualTo ("Remove"));
				Assert.That (new AgentRegistration (path, bridge).Configured, Is.True);
			} finally {
				owner.Close ();
			}
		}

		[TestCase (".claude.json")]
		[TestCase ("mcp-config.json")]
		[TestCase ("mcp_config.json")]
		[TestCase ("config.toml")]
		public void NewProfileCanBeConnectedRepairedAndRemoved (string file)
		{
			var path = Path.Combine (directory, "profile", file);
			var setup = new AgentRegistration (path, bridge);

			Assert.That (Directory.Exists (Path.GetDirectoryName (path)), Is.False);
			setup.Save (false);

			if (file.EndsWith (".json", StringComparison.Ordinal)) {
				using var json = JsonDocument.Parse (File.ReadAllBytes (path));
				var server = json.RootElement.GetProperty ("mcpServers").GetProperty ("doodlemail");

				Assert.That (server.GetProperty ("command").GetString (), Is.EqualTo (bridge));
				Assert.That (server.GetProperty ("args").GetArrayLength (), Is.Zero);
				if (file == "mcp-config.json")
					Assert.That (server.GetProperty ("type").GetString (), Is.EqualTo ("local"));
				if (file == ".claude.json")
					Assert.That (server.GetProperty ("type").GetString (), Is.EqualTo ("stdio"));
			}

			var connected = new AgentRegistration (path, bridge);

			Assert.That (connected.Configured, Is.True);
			Assert.That (connected.CanConnect, Is.False);

			var relocated = Path.Combine (directory, Path.GetFileName (bridge));
			var repair = new AgentRegistration (path, relocated);

			File.Move (bridge, relocated);
			Assert.That (repair.CanConnect && repair.CanRemove, Is.True);
			repair.Save (false);
			Assert.That (new AgentRegistration (path, relocated).Configured, Is.True);

			File.Delete (relocated);
			new AgentRegistration (path, relocated).Save (true);
			Assert.That (File.ReadAllText (path), Does.Not.Contain ("doodlemail"));
		}

		[TestCase (".claude.json", """{"projects":{"work":{"mcpServers":{"doodlemail":{"command":"custom"}}}},"mcpServers":{"other":{"command":"abc"}}}""")]
		[TestCase ("mcp-config.json", "{ \"other\": [1], \"mcpServers\": { // Keep this\n \"one\": { \"command\": \"abc\" }, }, }")]
		[TestCase ("mcp_config.json", "{\"mcpServers\":{\"one\":{\"command\":\"abc\"}},\"other\":123}")]
		[TestCase ("config.toml", "# local settings\r\nmodel = 'example'\r\n[mcp_servers.one]\r\ncommand = 'abc'\r\n")]
		public void UnrelatedSettingsAndCommentsSurviveRoundTrip (string file, string text)
		{
			var path = Path.Combine (directory, file);

			File.WriteAllText (path, text, Encoding.UTF8);
			var before = File.ReadAllBytes (path);

			new AgentRegistration (path, bridge).Save (false);
			new AgentRegistration (path, bridge).Save (true);
			Assert.That (File.ReadAllBytes (path), Is.EqualTo (before));
		}

		[TestCase ("mcp-config.json", "{\"mcpServers\":{\"doodlemail\":{\"command\":\"something-else\"}}}")]
		[TestCase ("config.toml", "[mcp_servers.\"doodlemail\"]\ncommand = 'something-else'")]
		[TestCase ("config.toml", "mcp_servers.doodlemail.command = 'something-else'")]
		public void NeverReplacesAnUnrelatedServer (string file, string text)
		{
			var path = Path.Combine (directory, file);

			File.WriteAllText (path, text);
			var setup = new AgentRegistration (path, bridge);

			Assert.That (setup.CanConnect || setup.CanRemove || setup.Configured, Is.False);
		}

		[TestCase ("mcp-config.json", "{\"mcpServers\":{},\"mcpServers\":{}}")]
		[TestCase ("mcp-config.json", "{\"mcpServers\":null}")]
		[TestCase ("config.toml", "[invalid")]
		public void RejectsAmbiguousOrInvalidProfiles (string file, string text)
		{
			var path = Path.Combine (directory, file);

			File.WriteAllText (path, text);
			Assert.Throws<InvalidDataException> (() => new AgentRegistration (path, bridge));
			Assert.That (File.ReadAllText (path), Is.EqualTo (text));
		}

		[Test]
		public void CustomOrRenamedServerBlocksDuplicateSetupAndRemoval ()
		{
			var path = Path.Combine (directory, "mcp-config.json");
			var command = JsonEncodedText.Encode (bridge);

			foreach (var name in new[] { "doodlemail", "mail" }) {
				File.WriteAllText (path, $"{{\"mcpServers\":{{\"{name}\":{{\"command\":\"{command}\",\"tools\":[\"list_accounts\"]}}}}}}");
				var setup = new AgentRegistration (path, bridge);

				Assert.That (setup.Configured, Is.True);
				Assert.That (setup.CanConnect || setup.CanRemove, Is.False);
			}
		}

		[Test]
		public void ChangesDuringConfirmationAreNotOverwritten ()
		{
			var path = Path.Combine (directory, "config.toml");
			const string changed = "model = 'new'";

			File.WriteAllText (path, "model = 'old'");
			var setup = new AgentRegistration (path, bridge);

			File.WriteAllText (path, changed);
			Assert.Throws<IOException> (() => setup.Save (false));
			Assert.That (File.ReadAllText (path), Is.EqualTo (changed));
			Assert.That (Directory.GetFiles (directory), Is.EqualTo (new[] { path }));
		}
	}
}
