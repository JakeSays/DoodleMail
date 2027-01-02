// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using DoodleMail.Storage;
using Microsoft.Data.Sqlite;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class MessageImageCacheTests
	{
		const long Large = 1L << 30;
		static readonly Uri Logo = new Uri ("https://a.example.test/logo.png");
		static readonly Uri Photo = new Uri ("https://a.example.test/photo.png?id=1#top");
		DirectoryInfo root = null!;
		Clock clock = null!;

		sealed class Clock : TimeProvider
		{
			internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;

			/// <summary>
			/// Gets the simulated time of the next cache operation.
			/// </summary>
			public override DateTimeOffset GetUtcNow () => Now;
		}

		[SetUp]
		public void SetUp ()
		{
			root = Directory.CreateTempSubdirectory ();
			clock = new Clock ();
		}

		[TearDown]
		public void TearDown ()
		{
			root.Delete (true);
		}

		string DatabasePath => Path.Combine (root.FullName, "cache", "message-images.db");

		MessageImageCache Open (long limit = Large)
		{
			return new MessageImageCache (Path.Combine (root.FullName, "cache"), limit, clock);
		}

		static MessageImageCache.Key Key (string html, Guid? account = null, string? id = null)
		{
			return MessageImageCache.MessageKey (account, id, new AuthoredHtml (Encoding.UTF8.GetBytes (html), "utf-8"));
		}

		static ReaderImage Image (int size, byte value = 1)
		{
			var bytes = new byte[size];

			Array.Fill (bytes, value);
			return new ReaderImage ("image/png", bytes);
		}

		/// <summary>
		/// Looking for a message must not create a file, while approvals and pictures survive a restart of the program.
		/// </summary>
		[Test]
		public async Task ApprovalAndPicturesSurviveARestart ()
		{
			var key = Key ("one");

			Assert.That (await Open ().ReadAsync (key), Is.Null);
			Assert.That (File.Exists (DatabasePath), Is.False);

			await Open ().SaveAsync (key, Logo, Image (10));
			var seen = await Open ().ReadAsync (key);

			Assert.That (seen!.Approved, Is.False, "A picture from a trusted host does not approve the message.");

			await Open ().ApproveAsync (key);
			await Open ().SaveAsync (key, Photo, new ReaderImage ("image/webp", [1, 2, 3]));
			var saved = await Open ().ReadAsync (key);
			var photo = saved!.Images[MessageImageCache.ImageHash (new Uri ("https://a.example.test/photo.png?id=1"))];

			Assert.That (saved.Approved, Is.True);
			Assert.That (saved.Images, Has.Count.EqualTo (2));
			Assert.That (photo.MimeType, Is.EqualTo ("image/webp"));
			Assert.That (photo.Bytes, Is.EqualTo (new byte[] { 1, 2, 3 }));
			Assert.That (await Open ().ReadAsync (Key ("two")), Is.Null);
		}

		/// <summary>
		/// The same newsletter in two accounts has two entries, and deleting an account removes only its own.
		/// </summary>
		[Test]
		public async Task DeletedAccountLosesItsEntries ()
		{
			var account = Guid.NewGuid ();
			var cache = Open ();

			await cache.ApproveAsync (Key ("one", account));
			await cache.SaveAsync (Key ("one", account), Logo, Image (10));
			await cache.ApproveAsync (Key ("one"));
			await cache.SaveAsync (Key ("one"), Logo, Image (20));
			await cache.RemoveAccountAsync (account);

			Assert.That (await cache.ReadAsync (Key ("one", account)), Is.Null);
			Assert.That ((await cache.ReadAsync (Key ("one")))!.Images.Values.Single ().Bytes, Has.Length.EqualTo (20));
			Assert.That (await cache.ClearAsync (), Is.True);
			Assert.That (await cache.ReadAsync (Key ("one")), Is.Null);
		}

		/// <summary>
		/// A message with the ID of an approved one, but with other HTML, gets neither its approval nor its pictures.
		/// </summary>
		[Test]
		public async Task ForgedMessageIdDoesNotReuseAnApproval ()
		{
			var cache = Open ();

			await cache.ApproveAsync (Key ("one", id: "<a@example.test>"));
			await cache.SaveAsync (Key ("one", id: "<a@example.test>"), Logo, Image (10));

			Assert.That (await cache.ReadAsync (Key ("forged", id: "<a@example.test>")), Is.Null);
			Assert.That ((await cache.ReadAsync (Key ("one", id: "a@example.test")))!.Approved, Is.True, "The brackets do not belong to the ID.");
		}

		/// <summary>
		/// Deleting a message removes its pictures from its own account only. Messages without an ID cannot be found this way.
		/// </summary>
		[Test]
		public async Task DeletedMessagesLoseTheirPictures ()
		{
			var account = Guid.NewGuid ();
			var cache = Open ();

			foreach (var key in new[] { Key ("one", account, "a@example.test"), Key ("one", null, "a@example.test"), Key ("two", account, "b@example.test"), Key ("none", account), Key ("none") }) {
				await cache.ApproveAsync (key);
				await cache.SaveAsync (key, Logo, Image (10));
			}

			await cache.RemoveMessagesAsync (account, ["a@example.test", "unknown@example.test"]);

			Assert.That (await cache.ReadAsync (Key ("one", account, "a@example.test")), Is.Null);
			Assert.That ((await cache.ReadAsync (Key ("two", account, "b@example.test")))!.Images, Has.Count.EqualTo (1));
			Assert.That ((await cache.ReadAsync (Key ("none", account)))!.Images, Has.Count.EqualTo (1));
			Assert.That (await cache.ReadLocalMessageIdsAsync (), Is.EqualTo (new[] { "a@example.test" }));

			await cache.RemoveMessagesAsync (null, ["a@example.test"]);
			Assert.That (await cache.ReadLocalMessageIdsAsync (), Is.Empty);
			Assert.That (await cache.ReadAsync (Key ("none")), Is.Not.Null);
		}

		/// <summary>
		/// A database from another version of the program is replaced, because it is only a cache.
		/// </summary>
		[Test]
		public async Task OtherFormatIsReplaced ()
		{
			Directory.CreateDirectory (Path.GetDirectoryName (DatabasePath)!);

			using (var db = new SqliteConnection (new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString ())) {
				using var cmd = db.CreateCommand ();

				db.Open ();
				cmd.CommandText = "CREATE TABLE messages (account TEXT, hash TEXT); CREATE TABLE images (hash TEXT); INSERT INTO messages VALUES ('', 'x')";
				cmd.ExecuteNonQuery ();
			}

			Assert.That (await Open ().ReadAsync (Key ("one")), Is.Null);
			await Open ().ApproveAsync (Key ("one"));
			Assert.That ((await Open ().ReadAsync (Key ("one")))!.Approved, Is.True);
		}

		/// <summary>
		/// The pictures of a message go together. A message that was viewed again stays longer, and approvals outlive their pictures.
		/// </summary>
		[Test]
		public async Task LimitRemovesPicturesThatWereNotViewedRecently ()
		{
			const int size = 100_000;
			var cache = Open (20 * size);

			for (int i = 0; i < 9; i++) {
				clock.Now = clock.Now.AddDays (1);
				await cache.ApproveAsync (Key ("approved " + i));
				await cache.SaveAsync (Key ("approved " + i), Logo, Image (size));
				await cache.SaveAsync (Key ("approved " + i), Photo, Image (size));
			}

			clock.Now = clock.Now.AddDays (2);
			Assert.That ((await cache.ReadAsync (Key ("approved 0")))!.Images, Has.Count.EqualTo (2));

			clock.Now = clock.Now.AddDays (1);
			await cache.SaveAsync (Key ("trusted"), Logo, Image (size));
			await cache.SaveAsync (Key ("trusted"), Photo, Image (size));

			var removed = await cache.ReadAsync (Key ("approved 1"));

			Assert.That (removed!.Images, Is.Empty);
			Assert.That (removed.Approved, Is.True);
			Assert.That ((await cache.ReadAsync (Key ("approved 0")))!.Images, Has.Count.EqualTo (2));
			Assert.That ((await cache.ReadAsync (Key ("approved 8")))!.Images, Has.Count.EqualTo (2));
			Assert.That ((await cache.ReadAsync (Key ("trusted")))!.Images, Has.Count.EqualTo (2));
			Assert.That (new FileInfo (DatabasePath).Length, Is.LessThanOrEqualTo (20 * size));

			// A smaller limit applies immediately, even if it has no room for a single picture.
			await cache.SetLimitAsync (size / 2);
			Assert.That ((await cache.ReadAsync (Key ("approved 8")))!.Images, Is.Empty);
			Assert.That (await cache.ReadAsync (Key ("trusted")), Is.Null);
			Assert.That (new FileInfo (DatabasePath).Length, Is.LessThanOrEqualTo (size / 2));
		}

		/// <summary>
		/// The limit 0 removes what is there and stores nothing afterwards, neither pictures nor approvals.
		/// </summary>
		[Test]
		public async Task LimitOfZeroTurnsTheCacheOff ()
		{
			var cache = Open ();

			await cache.ApproveAsync (Key ("one"));
			await cache.SetLimitAsync (0);
			await cache.ApproveAsync (Key ("two"));
			await cache.SaveAsync (Key ("two"), Logo, Image (10));

			Assert.That (await Open ().ReadAsync (Key ("one")), Is.Null);
			Assert.That (await Open ().ReadAsync (Key ("two")), Is.Null);
		}

		/// <summary>
		/// A damaged file behaves like an empty cache and does not disturb the reader.
		/// </summary>
		[Test]
		public async Task DamagedFileIsNotAnError ()
		{
			Directory.CreateDirectory (Path.GetDirectoryName (DatabasePath)!);
			await File.WriteAllTextAsync (DatabasePath, new string ('x', 5000));
			var cache = Open ();

			Assert.That (await cache.ReadAsync (Key ("one")), Is.Null);
			await cache.SaveAsync (Key ("one"), Logo, Image (10));
			Assert.That (await cache.ClearAsync (), Is.False);
		}

		/// <summary>
		/// The pictures of a decrypted message stay in memory, and plain text has no remote pictures.
		/// </summary>
		[AvaloniaTest]
		public async Task ReaderNeverStoresPicturesOfADecryptedMessage ()
		{
			var cache = Open ();
			var reader = new MessageReaderView { ImageCache = cache };
			var message = new MimeMessage { Body = new TextPart ("html") { Text = "<img src='https://a.example.test/logo.png'>" } };
			using var stream = new MemoryStream ();

			message.WriteTo (stream);
			stream.Position = 0;
			var content = MessageContent.Read (stream, CancellationToken.None);
			var key = MessageImageCache.MessageKey (null, content.Headers.MessageId, content.Authored!);

			reader.CreatePictures (content, true).Approve ();
			Assert.That (await cache.ReadAsync (key), Is.Null);

			reader.CreatePictures (content, false).Approve ();
			Assert.That ((await cache.ReadAsync (key))!.Approved, Is.True);
		}

		/// <summary>
		/// The button reports whether the images are gone, and a changed size waits for the user to save it.
		/// </summary>
		[AvaloniaTest]
		public async Task SettingsRemoveTheImagesAndReportTheResult ()
		{
			using var archive = new LocalStore (Path.Combine (root.FullName, "Local"));

			archive.Connect ("localhost");

			var settings = new SettingsWindow (new AccountBook (root.FullName), archive, false, _ => { }, () => { }, _ => throw new NotSupportedException (),
				(_, _, _, _) => throw new NotSupportedException (), (_, _) => throw new NotSupportedException ());
			var removal = new TaskCompletionSource<bool> ();
			int changes = 0;

			settings.ImageCacheSizeChanged += () => changes++;
			settings.RemoveImagesAsync = () => removal.Task;
			settings.Show ();

			try {
				settings.ImageCacheSize.Value = 0;
				Assert.That (settings.PreferenceFooter.IsVisible, Is.True);
				Assert.That (changes, Is.Zero);

				settings.RemoveImages.RaiseEvent (new RoutedEventArgs (Button.ClickEvent));
				Assert.That (settings.RemoveImages.IsEnabled, Is.False);
				removal.SetResult (true);
				await removal.Task;
				Dispatcher.UIThread.RunJobs ();
				Assert.That (settings.RemoveImages.IsEnabled, Is.True);
				Assert.That (settings.ImageCacheStatus.Text, Is.EqualTo (Localization.Settings.DownloadedImagesRemoved));
			} finally {
				settings.Close ();
			}
		}
	}
}
