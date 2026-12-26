namespace MediaPlayer
{
	/// <summary>A saved entry that the list does not show, because its file is not there now.</summary>
	/// <param name="After">The shown file that it follows, or an empty text when it comes before them all.</param>
	/// <param name="Values">The whole row, in the order of the database's column list.</param>
	public sealed record HiddenPlaylistRow(string After, VideoFileInfo File, object[] Values)
	{
		/// <summary>False for an old entry that is only kept for its data.</summary>
		public bool InPlaylist => System.Convert.ToInt64(Values[^1], System.Globalization.CultureInfo.InvariantCulture) == 1;
	}
}
