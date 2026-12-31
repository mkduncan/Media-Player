using System;

namespace MediaPlayer
{
	public enum WatchState { New, HalfSeen, Seen }

	/// <summary>What is known about a video: the place where it was left, whether it was ever seen to its end, and when it was last played.</summary>
	public readonly record struct WatchEntry(long PositionMs, long DurationMs, bool WasSeen, DateTime? LastPlayedUtc)
	{
		/// <summary>A place to go on from comes first, so a video that is watched again is half seen until its end.</summary>
		public WatchState State => PositionMs > 0 ? WatchState.HalfSeen : WasSeen ? WatchState.Seen : WatchState.New;

		/// <summary>How far the video was seen, from 0 to 1.</summary>
		public double Fraction => State switch
		{
			WatchState.HalfSeen when DurationMs > 0 => Math.Clamp(PositionMs / (double)DurationMs, 0, 1),
			WatchState.Seen => 1,
			_ => 0
		};
	}
}
