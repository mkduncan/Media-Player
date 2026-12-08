using System;
using System.Drawing;
using System.Drawing.Imaging;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Detailed per-face quality assessment used to down-weight blurry, small, occluded, badly lit,
	/// or extreme-pose detections during grouping and to exclude low-quality faces from attribute votes.
	/// </summary>
	public readonly record struct FaceQualityAssessment(
		float OverallScore,
		float ConfidenceScore,
		float SharpnessScore,
		float SizeScore,
		float PoseScore,
		float LightingScore,
		float OcclusionScore,
		float LaplacianVariance,
		float EstimatedYawRatio,
		float EstimatedRollDegrees,
		bool IsGoodForAttributes);

	/// <summary>
	/// Computes a fast, deterministic per-face quality score in <c>[0, 1]</c> from detector confidence,
	/// Laplacian sharpness variance, face pixel size, 5-point landmark pose geometry (yaw, pitch, roll),
	/// exposure/contrast checks, and boundary/occlusion heuristics.
	/// </summary>
	public static class FaceQualityScorer
	{
		/// <summary>Minimum composite quality required to participate in demographic attribute voting.</summary>
		public const float DefaultAttributeMinQuality = 0.42f;
		public const float MinSharpnessForAttributes = 0.20f;
		public const float MinSizeForAttributes = 0.20f;
		public const float MinPoseForAttributes = 0.20f;
		public const float MinLightingForAttributes = 0.35f;
		public const float MinOcclusionForAttributes = 0.40f;

		/// <summary>Minimum composite quality for strong centroid weighting during subject grouping.</summary>
		public const float MinGroupingWeight = 0.15f;

		public static FaceQualityAssessment Assess(Bitmap frame, FaceBox face)
		{
			ArgumentNullException.ThrowIfNull(frame);

			float confScore = ScoreConfidence(face.Score);
			float sizeScore = ScoreFaceSize(face.Width, face.Height);
			var (poseScore, yawRatio, rollDeg) = ScorePose(face);

			var roi = IntersectFaceRoi(frame.Width, frame.Height, face);
			float lapVar = 0f;
			float sharpnessScore = 0f;
			float lightingScore = 0f;
			float upperLowerBalance = 1f;

			if (roi.Width >= 6 && roi.Height >= 6)
			{
				using var alignedChip = FaceAligner.AlignFace112(frame, face);
				AnalyzeAlignedChipPixels(alignedChip, out lapVar, out lightingScore, out upperLowerBalance);
				sharpnessScore = ScoreSharpness(lapVar);
			}

			float occlusionScore = ScoreOcclusion(frame.Width, frame.Height, face, upperLowerBalance);

			float weighted =
				(0.20f * confScore) +
				(0.25f * sharpnessScore) +
				(0.20f * sizeScore) +
				(0.15f * poseScore) +
				(0.10f * lightingScore) +
				(0.10f * occlusionScore);

			// Soft multiplicative gates ensure severe blur, tiny faces, extreme darkness, or severe occlusion
			// cannot be masked by high detector confidence alone.
			float blurGate = Math.Clamp(sharpnessScore / 0.25f, 0.20f, 1.0f);
			float sizeGate = Math.Clamp(sizeScore / 0.20f, 0.20f, 1.0f);
			float lightGate = Math.Clamp(lightingScore / 0.25f, 0.25f, 1.0f);
			float occlGate = Math.Clamp(occlusionScore / 0.30f, 0.30f, 1.0f);

			float overall = Math.Clamp(weighted * blurGate * sizeGate * lightGate * occlGate, 0f, 1f);

			bool goodForAttributes =
				overall >= DefaultAttributeMinQuality &&
				sharpnessScore >= MinSharpnessForAttributes &&
				sizeScore >= MinSizeForAttributes &&
				poseScore >= MinPoseForAttributes &&
				lightingScore >= MinLightingForAttributes &&
				occlusionScore >= MinOcclusionForAttributes;

			return new FaceQualityAssessment(
				OverallScore: overall,
				ConfidenceScore: confScore,
				SharpnessScore: sharpnessScore,
				SizeScore: sizeScore,
				PoseScore: poseScore,
				LightingScore: lightingScore,
				OcclusionScore: occlusionScore,
				LaplacianVariance: lapVar,
				EstimatedYawRatio: yawRatio,
				EstimatedRollDegrees: rollDeg,
				IsGoodForAttributes: goodForAttributes);
		}

		/// <summary>Maps detector confidence in [0.35, 0.90+] smoothly into [0, 1].</summary>
		public static float ScoreConfidence(float detectorScore) =>
			Math.Clamp((detectorScore - 0.35f) / 0.55f, 0f, 1f);

		/// <summary>Maps minimum face box dimension in pixels smoothly into [0, 1] (16px -> 0, 112px+ -> 1).</summary>
		public static float ScoreFaceSize(float width, float height)
		{
			float minDim = MathF.Min(width, height);
			if (minDim <= 16f) return 0f;
			float linear = Math.Clamp((minDim - 16f) / 96f, 0f, 1f);
			return MathF.Pow(linear, 0.75f);
		}

		/// <summary>Maps Laplacian focus variance saturating cleanly into [0, 1] (80 -> 0.50, 320 -> 0.80).</summary>
		public static float ScoreSharpness(float laplacianVariance)
		{
			if (!float.IsFinite(laplacianVariance) || laplacianVariance <= 0f) return 0f;
			return Math.Clamp(laplacianVariance / (laplacianVariance + 80.0f), 0f, 1f);
		}

		/// <summary>
		/// Estimates frontal pose quality from SCRFD 5-point landmarks (left eye, right eye, nose tip,
		/// left mouth corner, right mouth corner).
		/// </summary>
		public static (float PoseScore, float YawRatio, float RollDegrees) ScorePose(FaceBox face)
		{
			if (face.Keypoints.Length < 5)
			{
				return (0.50f, 0f, 0f);
			}

			var leftEye = face.Keypoints[0];
			var rightEye = face.Keypoints[1];
			var nose = face.Keypoints[2];
			var leftMouth = face.Keypoints[3];
			var rightMouth = face.Keypoints[4];

			float eyeDx = rightEye.X - leftEye.X;
			float eyeDy = rightEye.Y - leftEye.Y;
			float eyeDist = float.Hypot(eyeDx, eyeDy);
			if (eyeDist < 2.0f)
			{
				return (0.10f, 1.0f, 0f);
			}

			// In-plane roll angle in degrees (0 = horizontal eyes).
			float rollRad = MathF.Atan2(eyeDy, eyeDx);
			float rollDeg = rollRad * (180f / MathF.PI);
			float absRoll = MathF.Abs(rollDeg);
			float rollScore = absRoll <= 12f
				? 1.0f
				: Math.Clamp(1.0f - (absRoll - 12f) / 48f, 0.15f, 1.0f);

			// Rotate landmarks into eye-aligned coordinate system to estimate yaw and pitch cleanly.
			float cos = eyeDx / eyeDist;
			float sin = eyeDy / eyeDist;
			float eyeMidX = (leftEye.X + rightEye.X) * 0.5f;
			float eyeMidY = (leftEye.Y + rightEye.Y) * 0.5f;
			float mouthMidX = (leftMouth.X + rightMouth.X) * 0.5f;
			float mouthMidY = (leftMouth.Y + rightMouth.Y) * 0.5f;

			float noseRelX = ((nose.X - eyeMidX) * cos) + ((nose.Y - eyeMidY) * sin);
			float noseRelY = (-(nose.X - eyeMidX) * sin) + ((nose.Y - eyeMidY) * cos);
			float mouthRelY = (-(mouthMidX - eyeMidX) * sin) + ((mouthMidY - eyeMidY) * cos);

			// Yaw ratio: 0 = nose centered between eyes, >= 1.0 = nose reaches an eye.
			// Use a smooth continuous decay (no discontinuous cliff at 1.45) calibrated on FairFace calibration_125
			// so readable 3/4 views remain eligible for calibrated confidence abstention while being down-weighted
			// in multi-frame temporal pooling and severe multi-axis distortion still fails MinPoseForAttributes.
			float yawRatio = MathF.Abs(noseRelX) / (eyeDist * 0.5f);
			float yawScore = yawRatio <= 0.35f
				? 1.0f
				: Math.Clamp(1.0f - (yawRatio - 0.35f) / 1.15f, 0.05f, 1.0f);

			// Pitch ratio: midpoint (0.53) between canonical ArcFace (0.494) and YuNet empirical frontal ratio (0.573).
			float pitchScore = 0.25f;
			if (mouthRelY > eyeDist * 0.35f)
			{
				float verticalRatio = noseRelY / mouthRelY;
				float pitchDev = MathF.Abs(verticalRatio - 0.53f);
				pitchScore = pitchDev <= 0.18f
					? 1.0f
					: Math.Clamp(1.0f - (pitchDev - 0.18f) / 0.42f, 0.15f, 1.0f);
			}

			float combined = Math.Clamp(yawScore * 0.60f + pitchScore * 0.22f + rollScore * 0.18f, 0f, 1f);
			return (combined, yawRatio, rollDeg);
		}

		private static float ScoreOcclusion(int frameWidth, int frameHeight, FaceBox face, float upperLowerBalance)
		{
			float score = 1.0f;

			// Penalize faces clipped against the frame edges.
			float margin = MathF.Max(2f, MathF.Min(face.Width, face.Height) * 0.04f);
			bool clippedLeft = face.X <= margin;
			bool clippedTop = face.Y <= margin;
			bool clippedRight = (face.X + face.Width) >= (frameWidth - margin);
			bool clippedBottom = (face.Y + face.Height) >= (frameHeight - margin);
			int clippedSides = (clippedLeft ? 1 : 0) + (clippedTop ? 1 : 0) + (clippedRight ? 1 : 0) + (clippedBottom ? 1 : 0);
			if (clippedSides == 1) score *= 0.82f;
			else if (clippedSides >= 2) score *= 0.55f;

			// Validate landmark integrity when 5-point landmarks exist.
			if (face.Keypoints.Length >= 5)
			{
				var leftEye = face.Keypoints[0];
				var rightEye = face.Keypoints[1];
				var nose = face.Keypoints[2];
				var leftMouth = face.Keypoints[3];
				var rightMouth = face.Keypoints[4];

				float eyeDist = float.Hypot(rightEye.X - leftEye.X, rightEye.Y - leftEye.Y);
				if (eyeDist < face.Width * 0.14f)
				{
					score *= 0.45f;
				}

				float eyeMidY = (leftEye.Y + rightEye.Y) * 0.5f;
				float mouthMidY = (leftMouth.Y + rightMouth.Y) * 0.5f;
				if (mouthMidY <= eyeMidY || nose.Y < eyeMidY - face.Height * 0.10f)
				{
					score *= 0.40f;
				}

				int outsideBox = 0;
				float tolX = face.Width * 0.12f;
				float tolY = face.Height * 0.12f;
				foreach (var kp in face.Keypoints)
				{
					if (kp.X < face.X - tolX || kp.X > face.X + face.Width + tolX ||
						kp.Y < face.Y - tolY || kp.Y > face.Y + face.Height + tolY)
					{
						outsideBox++;
					}
				}
				if (outsideBox > 0)
				{
					score *= MathF.Max(0.25f, 1.0f - (outsideBox * 0.25f));
				}
			}

			// Penalize extreme upper/lower half texture collapse (e.g., hand/mask/heavy shadow covering half the face).
			score *= Math.Clamp(upperLowerBalance, 0.35f, 1.0f);
			return Math.Clamp(score, 0f, 1f);
		}

		private static Rectangle IntersectFaceRoi(int frameWidth, int frameHeight, FaceBox face)
		{
			int x1 = Math.Clamp((int)MathF.Floor(face.X), 0, Math.Max(0, frameWidth - 1));
			int y1 = Math.Clamp((int)MathF.Floor(face.Y), 0, Math.Max(0, frameHeight - 1));
			int x2 = Math.Clamp((int)MathF.Ceiling(face.X + face.Width), x1, frameWidth);
			int y2 = Math.Clamp((int)MathF.Ceiling(face.Y + face.Height), y1, frameHeight);
			return new Rectangle(x1, y1, Math.Max(0, x2 - x1), Math.Max(0, y2 - y1));
		}

		/// <summary>
		/// Evaluates sharpness, lighting, and upper/lower contrast balance on the fixed 112×112 aligned
		/// face chip using 2×2 area-averaged 56×56 downsampling (eliminating point-sampling aliasing so the
		/// same face blur produces consistent sharpness scores regardless of source face pixel size).
		/// </summary>
		private static void AnalyzeAlignedChipPixels(
			Bitmap aligned112,
			out float laplacianVariance,
			out float lightingScore,
			out float upperLowerBalance)
		{
			const int chipSize = FaceAligner.AlignedSize; // 112
			const int gridSize = chipSize / 2;            // 56 (2×2 area-averaged)
			const int borderInset = 4;                    // exclude outer crop-seam border

			Bitmap? owned = null;
			Bitmap src = aligned112;
			if (aligned112.PixelFormat != PixelFormat.Format32bppArgb ||
				aligned112.Width != chipSize ||
				aligned112.Height != chipSize)
			{
				owned = FacePreprocessor.ResizeTo32bppArgb(aligned112, chipSize, chipSize);
				src = owned;
			}

			var gray = new float[gridSize * gridSize];
			double sumL = 0;
			double sumSqL = 0;
			int darkClipped = 0;
			int brightClipped = 0;
			double upperSum = 0, upperSq = 0;
			double lowerSum = 0, lowerSq = 0;
			int upperCount = 0, lowerCount = 0;
			int interiorTotal = 0;

			try
			{
				var lockRect = new Rectangle(0, 0, chipSize, chipSize);
				var data = src.LockBits(lockRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
				try
				{
					unsafe
					{
						byte* basePtr = (byte*)data.Scan0;
						int stride = data.Stride;
						for (int gy = 0; gy < gridSize; gy++)
						{
							int sy0 = gy * 2;
							byte* row0 = basePtr + sy0 * stride;
							byte* row1 = basePtr + (sy0 + 1) * stride;
							bool inInteriorY = gy >= borderInset && gy < gridSize - borderInset;
							bool isUpper = gy < gridSize / 2;

							for (int gx = 0; gx < gridSize; gx++)
							{
								int sx0 = gx * 2;
								byte* p00 = row0 + sx0 * 4;
								byte* p01 = p00 + 4;
								byte* p10 = row1 + sx0 * 4;
								byte* p11 = p10 + 4;

								// 2×2 area average in BT.709 luminance
								float l00 = (0.2126f * p00[2]) + (0.7152f * p00[1]) + (0.0722f * p00[0]);
								float l01 = (0.2126f * p01[2]) + (0.7152f * p01[1]) + (0.0722f * p01[0]);
								float l10 = (0.2126f * p10[2]) + (0.7152f * p10[1]) + (0.0722f * p10[0]);
								float l11 = (0.2126f * p11[2]) + (0.7152f * p11[1]) + (0.0722f * p11[0]);
								float lum = (l00 + l01 + l10 + l11) * 0.25f;
								gray[gy * gridSize + gx] = lum;

								if (inInteriorY && gx >= borderInset && gx < gridSize - borderInset)
								{
									interiorTotal++;
									sumL += lum;
									sumSqL += lum * lum;
									if (lum < 15f) darkClipped++;
									else if (lum > 245f) brightClipped++;

									if (isUpper)
									{
										upperSum += lum;
										upperSq += lum * lum;
										upperCount++;
									}
									else
									{
										lowerSum += lum;
										lowerSq += lum * lum;
										lowerCount++;
									}
								}
							}
						}
					}
				}
				finally
				{
					src.UnlockBits(data);
				}
			}
			finally
			{
				owned?.Dispose();
			}

			int total = Math.Max(1, interiorTotal);
			double meanL = sumL / total;
			double stdL = Math.Sqrt(Math.Max(0.0, (sumSqL / total) - (meanL * meanL)));
			double darkFrac = darkClipped / (double)total;
			double brightFrac = brightClipped / (double)total;

			// Compute discrete 4-neighbor Laplacian variance strictly on the interior of the 56×56 area-averaged chip.
			double lapSum = 0;
			double lapSqSum = 0;
			int lapCount = 0;
			int lapMin = borderInset + 1;
			int lapMax = gridSize - borderInset - 1;
			for (int y = lapMin; y < lapMax; y++)
			{
				int rowIdx = y * gridSize;
				for (int x = lapMin; x < lapMax; x++)
				{
					float center = gray[rowIdx + x];
					float lap = (4f * center) - gray[rowIdx + x - 1] - gray[rowIdx + x + 1] - gray[rowIdx - gridSize + x] - gray[rowIdx + gridSize + x];
					lapSum += lap;
					lapSqSum += lap * lap;
					lapCount++;
				}
			}

			double lapMean = lapCount > 0 ? lapSum / lapCount : 0.0;
			laplacianVariance = lapCount > 0
				? (float)Math.Max(0.0, (lapSqSum / lapCount) - (lapMean * lapMean))
				: 0f;

			// Exposure & contrast quality score
			float brightnessFactor = meanL switch
			{
				< 25.0 => (float)(meanL / 25.0) * 0.35f,
				< 48.0 => 0.35f + (float)((meanL - 25.0) / 23.0) * 0.65f,
				<= 215.0 => 1.0f,
				<= 242.0 => 1.0f - (float)((meanL - 215.0) / 27.0) * 0.70f,
				_ => 0.20f
			};
			float contrastFactor = Math.Clamp((float)(stdL / 24.0), 0.15f, 1.0f);
			float clipPenalty = 1.0f - (float)Math.Clamp((Math.Max(0.0, darkFrac - 0.30) + Math.Max(0.0, brightFrac - 0.30)) * 1.4, 0.0, 0.75);
			lightingScore = Math.Clamp(brightnessFactor * contrastFactor * clipPenalty, 0f, 1f);

			// Upper vs lower half local contrast ratio (catches single-half flat occlusion like solid bars/masks).
			double upperStd = upperCount > 0 ? Math.Sqrt(Math.Max(0.0, (upperSq / upperCount) - Math.Pow(upperSum / upperCount, 2))) : 0;
			double lowerStd = lowerCount > 0 ? Math.Sqrt(Math.Max(0.0, (lowerSq / lowerCount) - Math.Pow(lowerSum / lowerCount, 2))) : 0;
			double maxHalfStd = Math.Max(upperStd, lowerStd);
			double minHalfStd = Math.Min(upperStd, lowerStd);
			upperLowerBalance = maxHalfStd < 8.0
				? 0.40f
				: Math.Clamp((float)((minHalfStd / maxHalfStd) / 0.35), 0.45f, 1.0f);
		}
	}
}
