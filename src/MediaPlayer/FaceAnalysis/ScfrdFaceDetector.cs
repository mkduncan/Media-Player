using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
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
	/// The current buffalo_l det_10g model also uses 1 anchor per cell, not 2, so
	/// anchors-per-cell are inferred from the tensor row counts instead of hardcoded.
	/// </summary>
	public sealed class ScfrdFaceDetector : IDisposable
	{
		private readonly int[] _strides = { 8, 16, 32 };

		private readonly InferenceSession _session;
		private readonly string _inputName;
		private readonly float _scoreThreshold;
		private readonly float _nmsThreshold;
		private readonly int _topK;
		private bool _shapesLogged;
		private bool _layoutLogged;

		public ScfrdFaceDetector(string modelPath, float scoreThreshold = 0.35f, float nmsThreshold = 0.45f, int topK = 5000)
		{
			using var so = new SessionOptions();
			so.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
			_session = new InferenceSession(modelPath, so);
			_inputName = _session.InputMetadata.Keys.First();
			_scoreThreshold = scoreThreshold;
			_nmsThreshold = nmsThreshold;
			_topK = topK;
		}

		public IReadOnlyList<FaceBox> Detect(Bitmap bitmap)
		{
			if (bitmap.PixelFormat != PixelFormat.Format32bppArgb)
			{
				using var converted = new Bitmap(bitmap.Width, bitmap.Height, PixelFormat.Format32bppArgb);
				using (var g = Graphics.FromImage(converted))
				{
					g.DrawImage(bitmap, 0, 0);
				}

				return Detect(converted);
			}

			int inputW = bitmap.Width;
			int inputH = bitmap.Height;
			if (inputW <= 0 || inputH <= 0)
			{
				return Array.Empty<FaceBox>();
			}

			const int divisor = 32;
			int padW = ((inputW - 1) / divisor + 1) * divisor;
			int padH = ((inputH - 1) / divisor + 1) * divisor;

			var blob = new DenseTensor<float>(new[] { 1, 3, padH, padW });
			var bmpRect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
			var bmpData = bitmap.LockBits(bmpRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
			try
			{
				unsafe
				{
					byte* basePtr = (byte*)bmpData.Scan0;
					const float mean = 127.5f;
					const float scale = 128.0f;

					for (int y = 0; y < padH; y++)
					{
						for (int x = 0; x < padW; x++)
						{
							float r;
							float g;
							float b;
							if (x < inputW && y < inputH)
							{
								byte* px = basePtr + y * bmpData.Stride + x * 4;
								b = px[0];
								g = px[1];
								r = px[2];
							}
							else
							{
								r = g = b = 127.5f;
							}

							blob[0, 0, y, x] = (r - mean) / scale;
							blob[0, 1, y, x] = (g - mean) / scale;
							blob[0, 2, y, x] = (b - mean) / scale;
						}
					}
				}
			}
			finally
			{
				bitmap.UnlockBits(bmpData);
			}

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

			if (!TryResolveOutputs(outputs, out var scoreOutputs, out var bboxOutputs, out var kpsOutputs))
			{
				Logger.Log(Logger.Level.Error, $"SCRFD: unable to resolve outputs from tensors: {string.Join(", ", outputs.Select(o => o.Name))}");
				return Array.Empty<FaceBox>();
			}

			var rawFaces = new List<(RectangleF rect, float score, PointF[] keypoints)>();
			for (int si = 0; si < _strides.Length; si++)
			{
				int stride = _strides[si];
				int gridCols = padW / stride;
				int gridRows = padH / stride;
				int cells = gridCols * gridRows;
				var scoreTensor = scoreOutputs[si].Tensor;
				var bboxTensor = bboxOutputs[si].Tensor;
				var kpsTensor = kpsOutputs.Length == _strides.Length ? kpsOutputs[si].Tensor : null;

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

				if (!_layoutLogged)
				{
					Logger.Log(
						Logger.Level.Info,
						$"SCRFD stride {stride}: score='{scoreOutputs[si].Name}' bbox='{bboxOutputs[si].Name}' rows={scoreRows} grid={gridRows}x{gridCols} anchorsPerCell={anchorsPerCell}");
				}

				for (int i = 0; i < scoreRows; i++)
				{
					float score = Math.Clamp(scoreGet(i), 0f, 1f);
					if (score < _scoreThreshold)
					{
						continue;
					}

					int cellIndex = i / anchorsPerCell;
					int col = cellIndex % gridCols;
					int row = cellIndex / gridCols;

					float cx = col * stride;
					float cy = row * stride;

					// InsightFace SCRFD exports bbox distances in feature-map units.
					// Convert them back to pixels by multiplying by the current stride.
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

			_layoutLogged = true;

			if (rawFaces.Count == 0)
			{
				return Array.Empty<FaceBox>();
			}

			var boxes = rawFaces.Select(f => f.rect).ToList();
			var scores = rawFaces.Select(f => f.score).ToList();
			var keep = FaceGeometry.NonMaxSuppressionIndices(boxes, scores, _scoreThreshold, _nmsThreshold, _topK);

			var result = new List<FaceBox>(keep.Count);
			foreach (var idx in keep)
			{
				var clipped = Clip(boxes[idx], inputW, inputH);
				if (clipped.Width >= 4 && clipped.Height >= 4)
				{
					result.Add(new FaceBox(clipped.X, clipped.Y, clipped.Width, clipped.Height, scores[idx], rawFaces[idx].keypoints));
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

		private static RectangleF Clip(RectangleF box, int width, int height) =>
			RectangleF.FromLTRB(
				Math.Clamp(box.X, 0, width),
				Math.Clamp(box.Y, 0, height),
				Math.Clamp(box.Right, 0, width),
				Math.Clamp(box.Bottom, 0, height));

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
