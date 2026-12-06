using System;
using System.Collections.Generic;
using System.Drawing;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Common contract for local ONNX face detectors (<see cref="YuNetFaceDetector"/> and <see cref="ScfrdFaceDetector"/>).
	/// </summary>
	public interface IFaceDetector : IDisposable
	{
		string ModelName { get; }
		int InputSize { get; }

		IReadOnlyList<FaceBox> Detect(Bitmap bitmap);

		IReadOnlyList<FaceBox> Detect(
			Bitmap bitmap,
			bool enableSmallFaceTiling,
			float? scoreThresholdOverride = null);
	}
}
