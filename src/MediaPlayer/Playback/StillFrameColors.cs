using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace MediaPlayer
{
	/// <summary>
	/// Gives a saved still the colours that VLC's software filter gives the video. VLC's own snapshots are unusable
	/// while its filter runs on the graphics card, so stills are taken without it.
	/// </summary>
	internal static class StillFrameColors
	{
		public static void Apply(string pngPath, PictureAdjustments adjustments)
		{
			using var stream = new MemoryStream(File.ReadAllBytes(pngPath));
			using var picture = new Bitmap(stream);
			Apply(picture, adjustments);
			picture.Save(pngPath, ImageFormat.Png);
		}

		public static void Apply(Bitmap picture, PictureAdjustments adjustments)
		{
			var luma = BuildLumaTable(adjustments);
			bool hd = Math.Min(picture.Width, picture.Height) > 576;
			float kr = hd ? 0.2126f : 0.299f;
			float kb = hd ? 0.0722f : 0.114f;
			float kg = 1f - kr - kb;
			var data = picture.LockBits(new Rectangle(0, 0, picture.Width, picture.Height), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
			try
			{
				var row = new byte[picture.Width * 4];
				for (int y = 0; y < picture.Height; y++)
				{
					Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
					for (int x = 0; x < row.Length; x += 4)
					{
						float grey = kb * row[x] + kg * row[x + 1] + kr * row[x + 2];
						float changed = luma[(int)(16.5f + grey * 219f / 255f)];
						for (int c = 0; c < 3; c++)
						{
							row[x + c] = (byte)Math.Clamp(changed + adjustments.Saturation * (row[x + c] - grey) + 0.5f, 0f, 255f);
						}
					}
					Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
				}
			}
			finally
			{
				picture.UnlockBits(data);
			}
		}

		/// <summary>The table of VLC's adjust filter, from the video's brightness (16 to 235) to that of the picture (0 to 255).</summary>
		private static float[] BuildLumaTable(PictureAdjustments adjustments)
		{
			int contrast = (int)(adjustments.Contrast * 255);
			int offset = (int)((adjustments.Brightness - 1f) * 255) + 128 - contrast / 2;
			var table = new float[256];
			for (int i = 0; i < table.Length; i++)
			{
				double level = Math.Clamp(offset + contrast * i / 256, 0, 255) / 255.0;
				int changed = (int)(Math.Pow(level, 1.0 / adjustments.Gamma) * 255);
				table[i] = (changed - 16) * 255f / 219f;
			}
			return table;
		}
	}
}
