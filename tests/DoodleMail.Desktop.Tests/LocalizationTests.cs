// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Net;
using System.Resources;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DoodleMail.Desktop.Localization;
using DoodleMail.Storage;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	public class LocalizationTests
	{
		static Dictionary<string, string> ReadStrings (string path)
		{
			return XDocument.Load (path, LoadOptions.PreserveWhitespace).Root!.Elements ("data")
				.ToDictionary (item => item.Attribute ("name")!.Value, item => item.Element ("value")!.Value);
		}

		static string[] Placeholders (string value)
		{
			return Regex.Matches (value, @"\{\d+(?::[^{}]+)?\}").Select (match => match.Value).ToArray ();
		}

		/// <summary>
		/// Checks the compiled catalog for every source file, allowing individual translations to be absent.
		/// </summary>
		[Test]
		public void CatalogsLoadAndTranslationsPreserveFormatArguments ()
		{
			var directory = Path.Combine (TestContext.CurrentContext.TestDirectory, "Localization");
			var languages = new HashSet<string> { "en" };
			var assembly = typeof (App).Assembly;

			foreach (var path in Directory.EnumerateFiles (directory, "*.resx")) {
				var file = Path.GetFileNameWithoutExtension (path);
				var parts = file.Split ('.', 2);
				var culture = parts.Length == 1 ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo (parts[1]);
				var manager = new ResourceManager ($"DoodleMail.Desktop.Localization.{parts[0]}", assembly);
				var resources = manager.GetResourceSet (culture, true, false);
				var english = ReadStrings (Path.Combine (directory, parts[0] + ".resx"));
				var strings = parts.Length == 1 ? english : ReadStrings (path);

				Assert.That (resources, Is.Not.Null, file);
				if (parts.Length == 2)
					languages.Add (culture.Name);

				foreach (var (key, value) in strings) {
					var context = $"{file}: {key}";
					var original = parts[0] == "Counts" ? Regex.Replace (key, "(Zero|One|Two|Few|Many)$", "Other") : key;

					Assert.That (english.ContainsKey (original), Is.True, context);
					Assert.That (strings.ContainsKey (original), Is.True, $"{context} needs {original}");
					Assert.That (value, Is.Not.Empty, context);
					Assert.That (resources!.GetString (key)?.ReplaceLineEndings ("\n"), Is.EqualTo (value), context);
					Assert.That (CompositeFormat.Parse (value).MinimumArgumentCount,
						Is.EqualTo (CompositeFormat.Parse (english[original]).MinimumArgumentCount), context);
					Assert.That (Placeholders (value), Is.EquivalentTo (Placeholders (english[original])), context);
				}
			}

			Assert.That (languages, Is.EquivalentTo (Preferences.DisplayLanguages));
		}

		/// <summary>
		/// Slackware's broken aliases must not hide the primary families or valid localized names.
		/// </summary>
		[Test]
		public void FontChoicesExcludeEscapedAndMisdecodedBengaliAliases ()
		{
			var families = MailFontChoices.GetFamilies ([
				"Ani", "\u00e0\u00a6\u2026\u00e0\u00a6\u00a8\u00e0\u00a6\u00bf  Dvf",
				"Mitra Mono", @"\u09ae\u09bf\u09a4\u09cd\u09b0",
				"Mukti Narrow", "\u00e0\u00a6\u00ae\u00e0\u00a7\u0081\u00e0\u00a6\u2022\u00e0\u00a7\u008d\u00e0\u00a6\u00a4\u00e0\u00a6\u00bf",
				"Mukti Narrow", "মুক্তি  পাতনা", "さざなみゴシック", "À La Carte"
			]);

			Assert.That (families, Is.EquivalentTo (new[] { "Ani", "Mitra Mono", "Mukti Narrow", "মুক্তি  পাতনা", "さざなみゴシック", "À La Carte" }));
		}

		/// <summary>
		/// Desktop alerts use the account's folder-tree label, not the login behind a custom label.
		/// The sound preview must not identify any account.
		/// </summary>
		[Test]
		[SetUICulture ("en")]
		public void MailAlertIdentifiesOnlyTheReceivingAccount ()
		{
			var account = new MailAccount (Guid.NewGuid (), MailHost.Other, "login", "imap.example.org", 993) {
				Description = " Work\r\nInbox ", EmailAddress = "work@example.org"
			};

			Assert.That (MailAlert.Body (account), Is.EqualTo ("New mail for Work Inbox"));
			Assert.That (MailAlert.Body (account with { Description = "" }), Is.EqualTo ("New mail for work@example.org"));
			Assert.That (MailAlert.Body (null), Is.EqualTo (Shell.InboxAlert));
		}

		/// <summary>
		/// Reports one-click failures without displaying a personalized link from the exception.
		/// </summary>
		[Test]
		[SetUICulture ("en")]
		public void UnsubscribeFailureExplainsTheResponseWithoutDisclosingTheLink ()
		{
			const string link = "https://news.example.test/leave?token=private";
			var redirect = MainWindow.UnsubscribePostFailure (new HttpRequestException (link, null, HttpStatusCode.Found));
			var refused = MainWindow.UnsubscribePostFailure (new HttpRequestException (link, null, HttpStatusCode.MethodNotAllowed));
			var timeout = MainWindow.UnsubscribePostFailure (new TaskCanceledException (link));

			Assert.That (redirect, Does.Contain ("redirect").And.Contain ("HTTP 302").And.Not.Contain ("private"));
			Assert.That (refused, Does.Contain ("HTTP 405").And.Not.Contain ("redirect").And.Not.Contain ("private"));
			Assert.That (timeout, Does.Contain ("timed out").And.Not.Contain ("private"));
		}

		/// <summary>
		/// Checks the integer categories used to select translated count forms.
		/// </summary>
		[TestCase ("pl", 22, "Few")]
		[TestCase ("pl", 12, "Many")]
		[TestCase ("pl", 21, "Many")]
		[TestCase ("ru", 21, "One")]
		[TestCase ("ru", 11, "Many")]
		[TestCase ("ar", 0, "Zero")]
		[TestCase ("ar", 2, "Two")]
		[TestCase ("ar", 103, "Few")]
		[TestCase ("fr", 0, "One")]
		[TestCase ("ja", 1, "Other")]
		public void IntegerCountsUseTheLanguageCategory (string language, int count, string category)
		{
			Assert.That (Plural.Category (language, count), Is.EqualTo (category));
		}

		/// <summary>
		/// Verifies that an explicit UI language leaves regional number formatting alone.
		/// </summary>
		[Test]
		[SetUICulture ("en")]
		[SetCulture ("de-DE")]
		public void EnglishMessagesRespectRegionalNumberFormatting ()
		{
			Assert.That (Plural.Format (nameof (Counts.NewMessagesOther), 1), Is.EqualTo ("1 new message"));
			Assert.That (Plural.Format (nameof (Counts.NewMessagesOther), 0), Is.EqualTo ("0 new messages"));
			Assert.That (Plural.Format (nameof (Counts.MoveOther), 1200, "Inbox"), Is.EqualTo ("Move 1.200 messages to Inbox"));
		}
	}
}
