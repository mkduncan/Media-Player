using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Face detector backed by OpenCV Zoo's MIT-licensed YuNet (<c>face_detection_yunet_2023mar.onnx</c>, 233 KB).
	/// Matches OpenCV <c>FaceDetectorYN</c> (<c>modules/objdetect/src/face_detect.cpp</c>):
	/// 640×640 BGR <c>[0, 255]</c> float32 input with aspect-preserving top-left zero padding, anchor-free
	/// strides 8/16/32 with <c>sqrt(cls * obj)</c> confidence and 5 facial keypoints, plus an optional
	/// 2×2 overlapping tiled pass for small/distant faces on high-resolution frames.
	/// </summary>
	public sealed class YuNetFaceDetector : IFaceDetector
	{
		private static readonly int[] Strides = { 8, 16, 32 };

		private readonly InferenceSession _session;
		private readonly string _inputName;
		private readonly float _scoreThreshold;
		private readonly float _nmsThreshold;
		private readonly int _topK;
		private readonly int _inputSize;

		public YuNetFaceDetector(
			string modelPath,
			float scoreThreshold = Constants.FaceScanMinDetectionScore,
			float nmsThreshold = 0.35f,
			int topK = 5000,
			int inputSize = FacePreprocessor.ScfrdDefaultInputSize)
		{
			if (inputSize < 32 || inputSize % 32 != 0)
			{
				throw new ArgumentOutOfRangeException(nameof(inputSize), "YuNet input size must be a positive multiple of 32.");
			}

			if (!FaceOnnxModelManager.VerifyModelFileStrict(modelPath, FaceOnnxModelManager.YuNetFileName))
			{
				throw new System.IO.InvalidDataException(
					$"Refusing to load unverified or modified YuNet ONNX model '{System.IO.Path.GetFileName(modelPath)}'.");
			}

			using var so = FacialAnalyzer.CreateOptimizedSessionOptions();
			_session = new InferenceSession(modelPath, so);
			_inputName = _session.InputMetadata.Keys.First();
			_scoreThreshold = scoreThreshold;
			_nmsThreshold = nmsThreshold;
			_topK = topK;
			_inputSize = inputSize;
		}

		public string ModelName => FaceOnnxModelManager.YuNetFileName;
		public int InputSize => _inputSize;

		public IReadOnlyList<FaceBox> Detect(Bitmap bitmap) =>
			Detect(bitmap, enableSmallFaceTiling: false, scoreThresholdOverride: null);

		public IReadOnlyList<FaceBox> Detect(
			Bitmap bitmap,
			bool enableSmallFaceTiling,
			float? scoreThresholdOverride = null)
		{
			if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
			{
				return Array.Empty<FaceBox>();
			}

			float effectiveScore = scoreThresholdOverride ?? _scoreThreshold;
			var contentRect = FacePreprocessor.DetectLetterboxContentRect(bitmap);
			var baseDetections = DetectRegion(bitmap, contentRect, effectiveScore);

			if (!enableSmallFaceTiling ||
				(contentRect.Width <= _inputSize && contentRect.Height <= _inputSize))
			{
				return baseDetections;
			}

			var merged = new List<FaceBox>(baseDetections.Count + 16);
			merged.AddRange(baseDetections);

			var tiles = ScfrdFaceDetector.ComputeOverlapTiles(contentRect, overlapFraction: 0.18f);
			// Tiled passes rescue small/medium faces missed after full-frame downscaling.
			float maxTileFacePx = ScfrdFaceDetector.ComputeMaxTileFacePx(contentRect);

			foreach (var tile in tiles)
			{
				var tileDetections = DetectRegion(bitmap, tile, effectiveScore);
				foreach (var face in tileDetections)
				{
					if (MathF.Min(face.Width, face.Height) > maxTileFacePx)
					{
						continue;
					}

					if (IsClippedOnInternalTileSeam(face, tile, contentRect))
					{
						continue;
					}

					if (ScfrdFaceDetector.OverlapsBaseDetection(face, baseDetections))
					{
						continue;
					}

					merged.Add(face);
				}
			}

			if (merged.Count <= 1)
			{
				return merged;
			}

			var boxes = merged.Select(f => f.ToRectangleF()).ToList();
			var scores = merged.Select(f => f.Score).ToList();
			var keep = FaceGeometry.NonMaxSuppressionIndices(boxes, scores, effectiveScore, _nmsThreshold, _topK);
			var finalList = new List<FaceBox>(keep.Count);
			foreach (var idx in keep)
			{
				finalList.Add(merged[idx]);
			}

			return finalList;
		}

		internal IReadOnlyList<FaceBox> DetectRegion(Bitmap bitmap, Rectangle sourceRegion, float scoreThreshold)
		{
			if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0 || sourceRegion.Width <= 0 || sourceRegion.Height <= 0)
			{
				return Array.Empty<FaceBox>();
			}

			var blob = FacePreprocessor.BuildYuNetTensorForRegion(bitmap, sourceRegion, _inputSize, out var letterbox);

			using var rawOutputs = _session.Run(new[] { NamedOnnxValue.CreateFromTensor(_inputName, blob) });
			var byName = new Dictionary<string, Tensor<float>>(StringComparer.OrdinalIgnoreCase);
			foreach (var o in rawOutputs)
			{
				var t = o.AsTensor<float>();
				if (t != null)
				{
					byName[o.Name] = t;
				}
			}

			return DecodeOutputs(byName, letterbox, scoreThreshold, _nmsThreshold, _topK);
		}

		/// <summary>
		/// Pure YuNet output tensor decoder separated from ONNX Runtime session execution so known-answer
		/// tests can validate bounding-box, confidence, keypoint, NMS, and coordinate unmapping exactness.
		/// </summary>
		internal static IReadOnlyList<FaceBox> DecodeOutputs(
			IReadOnlyDictionary<string, Tensor<float>> outputsByName,
			ScfrdLetterboxInfo letterbox,
			float scoreThreshold,
			float nmsThreshold = 0.35f,
			int topK = 5000)
		{
			int padW = letterbox.InputSize;
			int padH = letterbox.InputSize;
			var rawFaces = new List<(RectangleF Rect, float Score, PointF[] Keypoints)>();

			foreach (var stride in Strides)
			{
				if (!outputsByName.TryGetValue($"cls_{stride}", out var cls) ||
					!outputsByName.TryGetValue($"obj_{stride}", out var obj) ||
					!outputsByName.TryGetValue($"bbox_{stride}", out var bbox))
				{
					continue;
				}

				outputsByName.TryGetValue($"kps_{stride}", out var kps);

				int cols = padW / stride;
				int rows = padH / stride;
				int total = cols * rows;

				for (int i = 0; i < total; i++)
				{
					float cScore = Math.Clamp(cls[0, i, 0], 0f, 1f);
					float oScore = Math.Clamp(obj[0, i, 0], 0f, 1f);
					float score = MathF.Sqrt(cScore * oScore);
					if (score < scoreThreshold)
					{
						continue;
					}

					int col = i % cols;
					int row = i / cols;

					float cx = (col + bbox[0, i, 0]) * stride;
					float cy = (row + bbox[0, i, 1]) * stride;
					float bw = MathF.Exp(bbox[0, i, 2]) * stride;
					float bh = MathF.Exp(bbox[0, i, 3]) * stride;

					var modelRect = RectangleF.FromLTRB(cx - bw * 0.5f, cy - bh * 0.5f, cx + bw * 0.5f, cy + bh * 0.5f);

					var modelKps = Array.Empty<PointF>();
					if (kps != null)
					{
						modelKps = new PointF[5];
						for (int k = 0; k < 5; k++)
						{
							float kx = (col + kps[0, i, k * 2]) * stride;
							float ky = (row + kps[0, i, k * 2 + 1]) * stride;
							modelKps[k] = new PointF(kx, ky);
						}
					}

					rawFaces.Add((modelRect, score, modelKps));
				}
			}

			if (rawFaces.Count == 0)
			{
				return Array.Empty<FaceBox>();
			}

			var boxes = rawFaces.Select(f => f.Rect).ToList();
			var scores = rawFaces.Select(f => f.Score).ToList();
			var keep = FaceGeometry.NonMaxSuppressionIndices(boxes, scores, scoreThreshold, nmsThreshold, topK);

			var result = new List<FaceBox>(keep.Count);
			foreach (var idx in keep)
			{
				var unmappedBox = letterbox.UnmapBox(boxes[idx]);
				if (unmappedBox.Width >= 4f && unmappedBox.Height >= 4f)
				{
					var unmappedKps = letterbox.UnmapKeypoints(rawFaces[idx].Keypoints);
					result.Add(new FaceBox(unmappedBox.X, unmappedBox.Y, unmappedBox.Width, unmappedBox.Height, scores[idx], unmappedKps));
				}
			}

			return result;
		}

		private static bool IsClippedOnInternalTileSeam(FaceBox face, Rectangle tile, Rectangle contentRect)
		{
			const float edgeTol = 2.5f;
			bool internalLeft = tile.Left > contentRect.Left && face.X <= tile.Left + edgeTol;
			bool internalRight = tile.Right < contentRect.Right && (face.X + face.Width) >= tile.Right - edgeTol;
			bool internalTop = tile.Top > contentRect.Top && face.Y <= tile.Top + edgeTol;
			bool internalBottom = tile.Bottom < contentRect.Bottom && (face.Y + face.Height) >= tile.Bottom - edgeTol;
			return internalLeft || internalRight || internalTop || internalBottom;
		}

		public void Dispose() => _session.Dispose();
	}
}
