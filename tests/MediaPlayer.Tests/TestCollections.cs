using Xunit;

namespace MediaPlayer.Tests
{
	[CollectionDefinition("DiskDatabase", DisableParallelization = true)]
	public sealed class DiskDatabaseCollection
	{
	}

	[CollectionDefinition("Smoke", DisableParallelization = true)]
	public sealed class SmokeCollection
	{
	}
}
