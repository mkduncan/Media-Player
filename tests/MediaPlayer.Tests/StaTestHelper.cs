using System;
using System.Threading;
using System.Windows.Forms;

namespace MediaPlayer.Tests
{
	internal static class StaTestHelper
	{
		private static readonly object StaGate = new();
		private static bool _winFormsInitialized;

		public static void Run(Action action, TimeSpan? timeout = null)
		{
			lock (StaGate)
			{
				Exception? caught = null;
				var thread = new Thread(() =>
				{
					try
					{
						if (!_winFormsInitialized)
						{
							Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
							Application.EnableVisualStyles();
							Application.SetCompatibleTextRenderingDefault(false);
							_winFormsInitialized = true;
						}
						action();
					}
					catch (Exception ex)
					{
						caught = ex;
					}
				});
				thread.SetApartmentState(ApartmentState.STA);
				thread.IsBackground = true;
				thread.Start();
				if (!thread.Join(timeout ?? TimeSpan.FromSeconds(90)))
				{
					throw new TimeoutException("STA test thread did not complete in time.");
				}

				if (caught != null)
				{
					throw caught;
				}
			}
		}
	}
}
