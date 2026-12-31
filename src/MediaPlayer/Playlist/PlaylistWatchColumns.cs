using System;
using System.Globalization;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	/// <summary>What the list says about a video that was or was not seen, and how it is sorted and filtered by that.</summary>
	internal static class PlaylistWatchColumns
	{
		private const string DayFormat = "yyyy-MM-dd";

		public static string DescribeState(VideoFileInfo file) => DescribeState(file.Watch);

		private static string DescribeState(WatchEntry watch) => watch.State switch
		{
			// The first and the last percent are not nothing and not all.
			WatchState.HalfSeen => UiStrings.Format("Watch_HalfSeen", Math.Clamp((int)(watch.Fraction * 100), 1, 99)),
			WatchState.Seen => UiStrings.Get("Watch_Seen"),
			_ => UiStrings.Get("Watch_New")
		};

		public static string DescribeLastPlayed(VideoFileInfo file) => DescribeLastPlayed(file.Watch);

		private static string DescribeLastPlayed(WatchEntry watch) =>
			watch.LastPlayedUtc?.ToLocalTime().ToString(DayFormat, CultureInfo.InvariantCulture) ?? string.Empty;

		/// <summary>New videos, then half seen ones by how far, then seen ones.</summary>
		public static int CompareState(VideoFileInfo a, VideoFileInfo b)
		{
			int byState = a.Watch.State.CompareTo(b.Watch.State);
			return byState != 0 ? byState : a.Watch.Fraction.CompareTo(b.Watch.Fraction);
		}

		public static int CompareLastPlayed(VideoFileInfo a, VideoFileInfo b) =>
			Nullable.Compare(a.Watch.LastPlayedUtc, b.Watch.LastPlayedUtc);

		/// <summary>The words of the column or the English ones, also only their beginning.</summary>
		public static bool MatchesState(VideoFileInfo file, string term)
		{
			var watch = file.WatchInFilter ?? file.Watch;
			return Begins(DescribeState(watch), term) || watch.State switch
			{
				WatchState.HalfSeen => Begins("half seen", term) || Begins("started", term),
				WatchState.Seen => Begins("seen", term) || Begins("watched", term),
				_ => Begins("new", term) || Begins("unseen", term) || Begins("unwatched", term)
			};
		}

		/// <summary>
		/// A day or a part of one (<c>2026-12</c>), <c>today</c>, <c>yesterday</c>, <c>never</c>, or one of the signs
		/// <c>&lt; &lt;= &gt; &gt;=</c> before a day or a part of one.
		/// </summary>
		public static bool MatchesLastPlayed(VideoFileInfo file, string term, DateTime today)
		{
			var day = DescribeLastPlayed(file.WatchInFilter ?? file.Watch);
			if (Is(term, "never")) return day.Length == 0;
			if (day.Length == 0) return false;
			if (Is(term, "today")) return day == Format(today);
			if (Is(term, "yesterday")) return day == Format(today.AddDays(-1));

			int signs = term.StartsWith("<=", StringComparison.Ordinal) || term.StartsWith(">=", StringComparison.Ordinal) ? 2 : term[0] is '<' or '>' ? 1 : 0;
			if (signs == 0) return day.Contains(term, StringComparison.OrdinalIgnoreCase);
			var limit = term[signs..].Trim();
			if (limit.Length == 0) return true;
			// Only the part of the day that was typed counts: <=2026-11 includes the whole of November.
			int order = string.CompareOrdinal(day[..Math.Min(day.Length, limit.Length)], limit);
			return (term[0] == '<' && order < 0) || (term[0] == '>' && order > 0) || (signs == 2 && order == 0);
		}

		private static bool Is(string term, string word) => string.Equals(term, word, StringComparison.OrdinalIgnoreCase);

		private static bool Begins(string text, string term) => text.StartsWith(term, StringComparison.CurrentCultureIgnoreCase);

		private static string Format(DateTime day) => day.ToString(DayFormat, CultureInfo.InvariantCulture);
	}
}
