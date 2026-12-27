// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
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

		static void Confirm (Window owner, bool yes)
		{
			var buttons = owner.OwnedWindows.Single ().GetLogicalDescendants ().OfType<Button> ();

			Click (buttons.Single (button => button.Content as string == (yes ? "_Yes" : "_No")));
		}

		[AvaloniaTest]
		public async Task PickerRequiresConfirmationAndRefreshesAfterEachChange ()
		{
			var path = Path.Combine (directory, "mcp-config.json");
			var client = new AgentClient ("Assistant", path, true, "https://example.org");
			var picker = new AgentSetup (bridge, () => [client]);
			var owner = new Window { Content = picker };
			var ready = new TaskCompletionSource ();
			var configured = new TaskCompletionSource ();

			picker.Connect.PropertyChanged += (_, e) => {
				if (e.Property == Button.IsVisibleProperty && picker.Connect.IsVisible)
					ready.TrySetResult ();
			};
			picker.Remove.PropertyChanged += (_, e) => {
				if (e.Property == Button.IsVisibleProperty && picker.Remove.IsVisible)
					configured.TrySetResult ();
			};

			try {
				owner.Show ();
				picker.Refresh ();
				await ready.Task.WaitAsync (TimeSpan.FromSeconds (5));
				Click (picker.Connect);
				Assert.That (File.Exists (path), Is.False);
				Confirm (owner, false);
				await Task.Yield ();
				Assert.That (File.Exists (path), Is.False);

				Click (picker.Connect);
				Confirm (owner, true);
				await configured.Task.WaitAsync (TimeSpan.FromSeconds (5));
				Assert.That (new AgentRegistration (path, bridge).Configured, Is.True);

				ready = new TaskCompletionSource ();
				Click (picker.Remove);
				Assert.That (new AgentRegistration (path, bridge).Configured, Is.True);
				Confirm (owner, true);
				await ready.Task.WaitAsync (TimeSpan.FromSeconds (5));
				Assert.That (new AgentRegistration (path, bridge).Configured, Is.False);
			} finally {
				owner.Close ();
			}
		}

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
