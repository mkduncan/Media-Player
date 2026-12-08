using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Face detector backed by InsightFace buffalo_l det_10g.onnx.
	///
	/// This SCRFD export is not stable about output tensor names. Some builds expose
	/// semantic names like score_8 / bbox_8, while others expose numeric names only.
	/// The detector therefore groups outputs by shape:
	/// - score tensors have width 1
	/// - bbox tensors have width 4
		/// - kps tensors have width 10
	///
	/// InsightFace buffalo_l det_10g.onnx uses 2 anchors per cell at strides 8, 16, and 32
	/// (e.g. 12800/3200/800 rows at 640×640); anchors-per-cell are inferred dynamically from
	/// the tensor row counts instead of hardcoded so 1-anchor and 2-anchor exports both decode cleanly.
	/// </summary>
	public sealed class ScfrdFaceDetector : IFaceDetector
	{
		private static readonly int[] Strides = { 8, 16, 32 };

		private readonly InferenceSession _session;
		private readonly string _inputName;
		private readonly float _scoreThreshold;
		private readonly float _nmsThreshold;
		private readonly int _topK;
		private readonly int _inputSize;
		private bool _shapesLogged;
		private bool _layoutLogged;

		public ScfrdFaceDetector(
			string modelPath,
			float scoreThreshold = 0.35f,
			float nmsThreshold = 0.45f,
			int topK = 5000,
			int inputSize = FacePreprocessor.ScfrdDefaultInputSize)
		{
			if (inputSize < 32 || inputSize % 32 != 0)
			{
				throw new ArgumentOutOfRangeException(nameof(inputSize), "SCRFD input size must be a positive multiple of 32.");
			}

			if (!FaceOnnxModelManager.VerifyModelFileStrict(modelPath, FaceOnnxModelManager.BuffaloDetFileName))
			{
				throw new System.IO.InvalidDataException(
					$"Refusing to load unverified or modified SCRFD ONNX model '{System.IO.Path.GetFileName(modelPath)}'.");
			}

			using var so = FacialAnalyzer.CreateOptimizedSessionOptions();
			_session = new InferenceSession(modelPath, so);
			_inputName = _session.InputMetadata.Keys.First();
			_scoreThreshold = scoreThreshold;
			_nmsThreshold = nmsThreshold;
			_topK = topK;
			_inputSize = inputSize;
		}

		public string ModelName => FaceOnnxModelManager.BuffaloDetFileName;
		public int InputSize => _inputSize;

		public IReadOnlyList<FaceBox> Detect(Bitmap bitmap) =>
			Detect(bitmap, enableSmallFaceTiling: false, scoreThresholdOverride: null);

		/// <summary>
		/// Detects faces in <paramref name="bitmap"/> using a letterbox-stripped base pass at <see cref="InputSize"/>
		/// plus an optional 2×2 overlapping tiled pass on high-resolution frames for small/distant faces.
		/// </summary>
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

			var tiles = ComputeOverlapTiles(contentRect, overlapFraction: 0.18f);
			// Tiled passes rescue small/medium faces missed after full-frame downscaling without over-capping partial large faces.
			float maxTileFacePx = ComputeMaxTileFacePx(contentRect);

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

					if (OverlapsBaseDetection(face, baseDetections))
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

		/// <summary>Computes a 2×2 overlapping tile grid covering <paramref name="contentRect"/>.</summary>
		internal static IReadOnlyList<Rectangle> ComputeOverlapTiles(Rectangle contentRect, float overlapFraction = 0.18f)
		{
			if (contentRect.Width <= 0 || contentRect.Height <= 0)
			{
				return Array.Empty<Rectangle>();
			}

			float frac = Math.Clamp(overlapFraction, 0.05f, 0.35f);
			int tileW = Math.Clamp((int)MathF.Ceiling(contentRect.Width * (0.5f + frac * 0.5f)), 32, contentRect.Width);
			int tileH = Math.Clamp((int)MathF.Ceiling(contentRect.Height * (0.5f + frac * 0.5f)), 32, contentRect.Height);

			int x0 = contentRect.X;
			int x1 = contentRect.Right - tileW;
			int y0 = contentRect.Y;
			int y1 = contentRect.Bottom - tileH;

			return new[]
			{
				new Rectangle(x0, y0, tileW, tileH),
				new Rectangle(x1, y0, tileW, tileH),
				new Rectangle(x0, y1, tileW, tileH),
				new Rectangle(x1, y1, tileW, tileH)
			};
		}

		/// <summary>
		/// Maximum face side length (pixels) eligible to be added from the 2×2 tiled pass, keeping tiled
		/// passes focused on small-to-medium faces missed after full-frame downscaling while allowing
		/// recovery of faces larger than 112 px on high-resolution frames.
		/// </summary>
		internal static float ComputeMaxTileFacePx(Rectangle contentRect) =>
			MathF.Max(140f, MathF.Min(contentRect.Width, contentRect.Height) * 0.28f);

		/// <summary>
		/// Returns true when a small-face tile detection is already covered by a full-frame base detection
		/// (nested sub-face or shifted partial crop with IoMin >= 0.45), preventing tiled passes from emitting
		/// duplicate faces on close-ups without suppressing distinct smaller faces near a base box corner.
		/// </summary>
		internal static bool OverlapsBaseDetection(FaceBox tileFace, IReadOnlyList<FaceBox> baseDetections)
		{
			if (baseDetections.Count == 0)
			{
				return false;
			}

			var tileRect = tileFace.ToRectangleF();
			float tileArea = tileRect.Width * tileRect.Height;
			if (tileArea <= 0f)
			{
				return true;
			}

			foreach (var baseFace in baseDetections)
			{
				var baseRect = baseFace.ToRectangleF();
				float baseArea = baseRect.Width * baseRect.Height;
				if (baseArea <= 0f)
				{
					continue;
				}

				var inter = RectangleF.Intersect(tileRect, baseRect);
				if (inter.IsEmpty || inter.Width <= 0f || inter.Height <= 0f)
				{
					continue;
				}

				float interArea = inter.Width * inter.Height;
				float minArea = MathF.Min(tileArea, baseArea);
				if ((interArea / minArea) >= 0.45f)
				{
					return true;
				}
			}

			return false;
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

		internal IReadOnlyList<FaceBox> DetectRegion(Bitmap bitmap, Rectangle sourceRegion, float scoreThreshold)
		{
			if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0 || sourceRegion.Width <= 0 || sourceRegion.Height <= 0)
			{
				return Array.Empty<FaceBox>();
			}

			var blob = FacePreprocessor.BuildScfrdTensorForRegion(bitmap, sourceRegion, _inputSize, out var letterbox);

			var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(_inputName, blob) };
			using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> rawOutputs = _session.Run(inputs);

			var outputs = new List<(string Name, Tensor<float> Tensor)>();
			foreach (var o in rawOutputs)
			{
				var tensor = o.AsTensor<float>();
				if (tensor != null)
				{
					outputs.Add((o.Name, tensor));
				}
			}

			if (!_shapesLogged)
			{
				_shapesLogged = true;
				foreach (var output in outputs)
				{
					Logger.Log(Logger.Level.Info, $"SCRFD output '{output.Name}': [{string.Join("x", output.Tensor.Dimensions.ToArray())}]");
				}
			}

			var decoded = DecodeOutputs(outputs, letterbox, scoreThreshold, _nmsThreshold, _topK, logLayout: !_layoutLogged);
			_layoutLogged = true;
			return decoded;
		}

		/// <summary>
		/// Pure SCRFD output tensor decoder separated from ONNX Runtime session execution so known-answer
		/// tests can verify anchor inference, stride scaling, keypoint decoding, NMS, and coordinate unmapping.
		/// </summary>
		internal static IReadOnlyList<FaceBox> DecodeOutputs(
			IReadOnlyList<(string Name, Tensor<float> Tensor)> outputs,
			ScfrdLetterboxInfo letterbox,
			float scoreThreshold,
			float nmsThreshold = 0.45f,
			int topK = 5000,
			bool logLayout = false)
		{
			if (!TryResolveOutputs(outputs, out var scoreOutputs, out var bboxOutputs, out var kpsOutputs))
			{
				Logger.Log(Logger.Level.Error, $"SCRFD: unable to resolve outputs from tensors: {string.Join(", ", outputs.Select(o => o.Name))}");
				return Array.Empty<FaceBox>();
			}

			int padW = letterbox.InputSize;
			int padH = letterbox.InputSize;
			var rawFaces = new List<(RectangleF rect, float score, PointF[] keypoints)>();
			for (int si = 0; si < Strides.Length; si++)
			{
				int stride = Strides[si];
				int gridCols = padW / stride;
				int gridRows = padH / stride;
				int cells = gridCols * gridRows;
				var scoreTensor = scoreOutputs[si].Tensor;
				var bboxTensor = bboxOutputs[si].Tensor;
				var kpsTensor = kpsOutputs.Length == Strides.Length ? kpsOutputs[si].Tensor : null;

				if (!TryGetRowCount(scoreTensor, 1, out int scoreRows) ||
					!TryGetRowCount(bboxTensor, 4, out int bboxRows) ||
					scoreRows != bboxRows ||
					scoreRows <= 0)
				{
					Logger.Log(Logger.Level.Warning, $"SCRFD: incompatible score/bbox rows for stride {stride}.");
					continue;
				}

				if (scoreRows % cells != 0)
				{
					Logger.Log(Logger.Level.Warning, $"SCRFD: score rows {scoreRows} are not divisible by cells {cells} for stride {stride}.");
					continue;
				}

				int anchorsPerCell = scoreRows / cells;
				var scoreGet = BuildScalarAccessor(scoreTensor, scoreRows);
				var bboxGet = BuildVectorAccessor(bboxTensor, scoreRows, 4);
				var kpsGet = kpsTensor == null ? null : BuildVectorAccessor(kpsTensor, scoreRows, 10);
				if (scoreGet == null || bboxGet == null)
				{
					Logger.Log(Logger.Level.Warning, $"SCRFD: unsupported tensor layout for stride {stride}.");
					continue;
				}

				if (logLayout)
				{
					Logger.Log(
						Logger.Level.Info,
						$"SCRFD stride {stride}: score='{scoreOutputs[si].Name}' bbox='{bboxOutputs[si].Name}' rows={scoreRows} grid={gridRows}x{gridCols} anchorsPerCell={anchorsPerCell}");
				}

				for (int i = 0; i < scoreRows; i++)
				{
					float score = Math.Clamp(scoreGet(i), 0f, 1f);
					if (score < scoreThreshold)
					{
						continue;
					}

					int cellIndex = i / anchorsPerCell;
					int col = cellIndex % gridCols;
					int row = cellIndex / gridCols;

					float cx = col * stride;
					float cy = row * stride;

					// InsightFace SCRFD exports bbox distances in feature-map units.
					// Convert them back to canvas pixels by multiplying by the current stride.
					float left = bboxGet(i, 0) * stride;
					float top = bboxGet(i, 1) * stride;
					float right = bboxGet(i, 2) * stride;
					float bottom = bboxGet(i, 3) * stride;

					float x1 = cx - left;
					float y1 = cy - top;
					float x2 = cx + right;
					float y2 = cy + bottom;
					var keypoints = kpsGet == null ? Array.Empty<PointF>() : DecodeKeypoints(kpsGet, i, cx, cy, stride);
					rawFaces.Add((RectangleF.FromLTRB(x1, y1, x2, y2), score, keypoints));
				}
			}

			if (rawFaces.Count == 0)
			{
				return Array.Empty<FaceBox>();
			}

			var boxes = rawFaces.Select(f => f.rect).ToList();
			var scores = rawFaces.Select(f => f.score).ToList();
			var keep = FaceGeometry.NonMaxSuppressionIndices(boxes, scores, scoreThreshold, nmsThreshold, topK);

			var result = new List<FaceBox>(keep.Count);
			foreach (var idx in keep)
			{
				var unmappedBox = letterbox.UnmapBox(boxes[idx]);
				if (unmappedBox.Width >= 4 && unmappedBox.Height >= 4)
				{
					var unmappedKps = letterbox.UnmapKeypoints(rawFaces[idx].keypoints);
					result.Add(new FaceBox(unmappedBox.X, unmappedBox.Y, unmappedBox.Width, unmappedBox.Height, scores[idx], unmappedKps));
				}
			}

			return result;
		}

		private static int StrideOf(string outputName) =>
			int.Parse(outputName.AsSpan(outputName.LastIndexOf('_') + 1), System.Globalization.CultureInfo.InvariantCulture);

		private static bool TryResolveOutputs(
			IReadOnlyList<(string Name, Tensor<float> Tensor)> outputs,
			out (string Name, Tensor<float> Tensor)[] scoreOutputs,
			out (string Name, Tensor<float> Tensor)[] bboxOutputs,
			out (string Name, Tensor<float> Tensor)[] kpsOutputs)
		{
			scoreOutputs = Array.Empty<(string Name, Tensor<float> Tensor)>();
			bboxOutputs = Array.Empty<(string Name, Tensor<float> Tensor)>();
			kpsOutputs = Array.Empty<(string Name, Tensor<float> Tensor)>();

			var namedScore = outputs.Where(o => o.Name is "score_8" or "score_16" or "score_32").OrderBy(o => StrideOf(o.Name)).ToArray();
			var namedBbox = outputs.Where(o => o.Name is "bbox_8" or "bbox_16" or "bbox_32").OrderBy(o => StrideOf(o.Name)).ToArray();
			var namedKps = outputs.Where(o => o.Name is "kps_8" or "kps_16" or "kps_32").OrderBy(o => StrideOf(o.Name)).ToArray();
			if (namedScore.Length == 3 && namedBbox.Length == 3)
			{
				scoreOutputs = new[] { namedScore[0], namedScore[1], namedScore[2] };
				bboxOutputs = new[] { namedBbox[0], namedBbox[1], namedBbox[2] };
				if (namedKps.Length == 3)
				{
					kpsOutputs = new[] { namedKps[0], namedKps[1], namedKps[2] };
				}

				return true;
			}

			var inferredScores = outputs
				.Select(o => new { Output = o, IsMatch = TryGetRowCount(o.Tensor, 1, out int rows), Rows = rows })
				.Where(x => x.IsMatch)
				.OrderByDescending(x => x.Rows)
				.Select(x => x.Output)
				.Take(3)
				.ToArray();

			var inferredBboxes = outputs
				.Select(o => new { Output = o, IsMatch = TryGetRowCount(o.Tensor, 4, out int rows), Rows = rows })
				.Where(x => x.IsMatch)
				.OrderByDescending(x => x.Rows)
				.Select(x => x.Output)
				.Take(3)
				.ToArray();

			var inferredKps = outputs
				.Select(o => new { Output = o, IsMatch = TryGetRowCount(o.Tensor, 10, out int rows), Rows = rows })
				.Where(x => x.IsMatch)
				.OrderByDescending(x => x.Rows)
				.Select(x => x.Output)
				.Take(3)
				.ToArray();

			if (inferredScores.Length != 3 || inferredBboxes.Length != 3)
			{
				return false;
			}

			scoreOutputs = inferredScores;
			bboxOutputs = inferredBboxes;
			if (inferredKps.Length == 3)
			{
				kpsOutputs = inferredKps;
			}

			return true;
		}

		private static bool TryGetRowCount(Tensor<float> tensor, int vectorWidth, out int rows)
		{
			rows = 0;
			var dims = tensor.Dimensions.ToArray();

			if (vectorWidth == 1 && dims.Length == 1)
			{
				rows = (int)dims[0];
				return true;
			}

			if (dims.Length == 2 && dims[1] == vectorWidth)
			{
				rows = (int)dims[0];
				return true;
			}

			if (vectorWidth == 1 && dims.Length == 2 && dims[0] == 1)
			{
				rows = (int)dims[1];
				return true;
			}

			if (dims.Length == 3 && dims[0] == 1 && dims[2] == vectorWidth)
			{
				rows = (int)dims[1];
				return true;
			}

			if (vectorWidth == 1 && dims.Length == 3 && dims[0] == 1)
			{
				rows = (int)(dims[1] * dims[2]);
				return true;
			}

			if (dims.Length == 4 && dims[0] == 1 && dims[3] == vectorWidth)
			{
				rows = (int)(dims[1] * dims[2]);
				return true;
			}

			if (dims.Length == 4 && dims[0] == 1 && dims[1] == vectorWidth)
			{
				rows = (int)(dims[2] * dims[3]);
				return true;
			}

			return false;
		}

		private static Func<int, float>? BuildScalarAccessor(Tensor<float> tensor, int rows)
		{
			var dims = tensor.Dimensions.ToArray();

			if (dims.Length == 1 && dims[0] == rows)
			{
				return i => tensor[i];
			}

			if (dims.Length == 2 && dims[0] == rows && dims[1] == 1)
			{
				return i => tensor[i, 0];
			}

			if (dims.Length == 2 && dims[0] == 1 && dims[1] == rows)
			{
				return i => tensor[0, i];
			}

			if (dims.Length == 3 && dims[0] == 1 && dims[1] == rows && dims[2] == 1)
			{
				return i => tensor[0, i, 0];
			}

			if (dims.Length == 3 && dims[0] == 1 && dims[1] * dims[2] == rows)
			{
				int cols = (int)dims[2];
				return i => tensor[0, i / cols, i % cols];
			}

			if (dims.Length == 4 && dims[0] == 1 && dims[1] == 1 && dims[2] * dims[3] == rows)
			{
				int cols = (int)dims[3];
				return i => tensor[0, 0, i / cols, i % cols];
			}

			if (dims.Length == 4 && dims[0] == 1 && dims[3] == 1 && dims[1] * dims[2] == rows)
			{
				int cols = (int)dims[2];
				return i => tensor[0, i / cols, i % cols, 0];
			}

			return null;
		}

		private static Func<int, int, float>? BuildVectorAccessor(Tensor<float> tensor, int rows, int minChannels)
		{
			var dims = tensor.Dimensions.ToArray();

			if (dims.Length == 2 && dims[0] == rows && dims[1] >= minChannels)
			{
				return (i, k) => tensor[i, k];
			}

			if (dims.Length == 3 && dims[0] == 1 && dims[1] == rows && dims[2] >= minChannels)
			{
				return (i, k) => tensor[0, i, k];
			}

			if (dims.Length == 4 && dims[0] == 1 && dims[3] >= minChannels && dims[1] * dims[2] == rows)
			{
				int cols = (int)dims[2];
				return (i, k) => tensor[0, i / cols, i % cols, k];
			}

			if (dims.Length == 4 && dims[0] == 1 && dims[1] >= minChannels && dims[2] * dims[3] == rows)
			{
				int cols = (int)dims[3];
				return (i, k) => tensor[0, k, i / cols, i % cols];
			}

			return null;
		}

		private static PointF[] DecodeKeypoints(Func<int, int, float> kpsGet, int rowIndex, float cx, float cy, int stride)
		{
			var points = new PointF[5];
			for (int i = 0; i < points.Length; i++)
			{
				float px = cx + (kpsGet(rowIndex, i * 2) * stride);
				float py = cy + (kpsGet(rowIndex, i * 2 + 1) * stride);
				points[i] = new PointF(px, py);
			}

			return points;
		}

		public void Dispose() => _session.Dispose();
	}
}
