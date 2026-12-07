using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace MediaPlayer.FaceAnalysis
{
	public sealed class FaceTrackAssigner
	{
		private readonly float _matchIoUThreshold;
		private readonly int _maxMissedFrames;
		private readonly TimeSpan _staticIgnoreAfter;
		private readonly float _staticMovementTolerancePx;
		private int _nextId = 1;
		private readonly List<TrackedFace> _tracks = new();
		private readonly object _sync = new();

		public FaceTrackAssigner(
			float matchIoUThreshold,
			int maxMissedFrames,
			TimeSpan? staticIgnoreAfter = null,
			float staticMovementTolerancePx = Constants.FaceStaticMovementTolerancePx)
		{
			_matchIoUThreshold = matchIoUThreshold;
			_maxMissedFrames = maxMissedFrames;
			_staticIgnoreAfter = staticIgnoreAfter ?? TimeSpan.FromSeconds(Constants.FaceStaticIgnoreAfterSeconds);
			_staticMovementTolerancePx = staticMovementTolerancePx;
		}

		public void Reset()
		{
			lock (_sync)
			{
				_tracks.Clear();
				_nextId = 1;
			}
		}

		/// <summary>
		/// Assigns stable IDs using greedy maximum-IoU matching between previous tracks and current detections.
		/// </summary>
		/// <remarks>Thread-safe with respect to <see cref="Reset"/>; the returned list is a snapshot.</remarks>
		public IReadOnlyList<TrackedFace> Update(IReadOnlyList<FaceBox> detections, DateTimeOffset? now = null)
		{
			lock (_sync)
			{
				return UpdateCore(detections, now).ToArray();
			}
		}

		private IEnumerable<TrackedFace> UpdateCore(IReadOnlyList<FaceBox> detections, DateTimeOffset? now)
		{
			var timestamp = now ?? DateTimeOffset.UtcNow;

			foreach (var t in _tracks)
			{
				t.MissedFrames++;
			}

			var detRects = detections.Select(d => d.ToRectangleF()).ToList();
			var unmatchedTracks = new HashSet<int>(Enumerable.Range(0, _tracks.Count));
			var unmatchedDets = new HashSet<int>(Enumerable.Range(0, detections.Count));

			var pairs = new List<(float iou, int ti, int di)>();
			for (int ti = 0; ti < _tracks.Count; ti++)
			{
				var tb = _tracks[ti].Box.ToRectangleF();
				for (int di = 0; di < detections.Count; di++)
				{
					var iou = FaceGeometry.IoU(tb, detRects[di]);
					if (iou >= _matchIoUThreshold)
					{
						pairs.Add((iou, ti, di));
					}
				}
			}

			pairs.Sort((a, b) => b.iou.CompareTo(a.iou));
			foreach (var (_, ti, di) in pairs)
			{
				if (!unmatchedTracks.Contains(ti) || !unmatchedDets.Contains(di))
				{
					continue;
				}

				var track = _tracks[ti];
				ApplyDetection(track, detections[di], timestamp);
				unmatchedTracks.Remove(ti);
				unmatchedDets.Remove(di);
			}

			foreach (var di in unmatchedDets)
			{
				var detection = detections[di];
				_tracks.Add(new TrackedFace
				{
					Id = _nextId++,
					Box = detection,
					Keypoints = CloneKeypoints(detection.Keypoints),
					MissedFrames = 0,
					LastMotionRectangle = detection.ToRectangleF(),
					StaticSinceUtc = timestamp,
					IsIgnoredAsStatic = false
				});
			}

			_tracks.RemoveAll(t => t.MissedFrames > _maxMissedFrames);

			return _tracks
				.Where(t => t.MissedFrames == 0 && !t.IsIgnoredAsStatic)
				.OrderBy(t => t.Id)
				.ToList();
		}

		/// <summary>Exponential moving average smoothing factor for live bounding-box coordinates.</summary>
		public const float BoxSmoothingAlpha = 0.55f;

		private void ApplyDetection(TrackedFace track, FaceBox detection, DateTimeOffset timestamp)
		{
			bool wasContinuouslyVisible = track.MissedFrames <= 1;
			bool moved = !wasContinuouslyVisible || HasMeaningfulMovement(track.LastMotionRectangle, detection.ToRectangleF());

			if (wasContinuouslyVisible && track.Box.Width > 0f && track.Box.Height > 0f)
			{
				const float a = BoxSmoothingAlpha;
				const float b = 1f - BoxSmoothingAlpha;
				float x = (a * detection.X) + (b * track.Box.X);
				float y = (a * detection.Y) + (b * track.Box.Y);
				float w = (a * detection.Width) + (b * track.Box.Width);
				float h = (a * detection.Height) + (b * track.Box.Height);
				track.Box = new FaceBox(x, y, w, h, detection.Score, detection.Keypoints);
			}
			else
			{
				track.Box = detection;
			}

			track.Keypoints = CloneKeypoints(detection.Keypoints);
			track.MissedFrames = 0;

			if (track.StaticSinceUtc == default || moved)
			{
				track.StaticSinceUtc = timestamp;
				track.LastMotionRectangle = detection.ToRectangleF();
				track.IsIgnoredAsStatic = false;
				return;
			}

			track.IsIgnoredAsStatic = timestamp - track.StaticSinceUtc >= _staticIgnoreAfter;
		}

		private bool HasMeaningfulMovement(RectangleF previous, RectangleF current)
		{
			float dynamicTolerance = Math.Max(
				_staticMovementTolerancePx,
				Math.Max(Math.Max(previous.Width, previous.Height), Math.Max(current.Width, current.Height)) * 0.02f);

			float prevCx = previous.X + previous.Width / 2f;
			float prevCy = previous.Y + previous.Height / 2f;
			float currCx = current.X + current.Width / 2f;
			float currCy = current.Y + current.Height / 2f;

			return
				Math.Abs(prevCx - currCx) > dynamicTolerance ||
				Math.Abs(prevCy - currCy) > dynamicTolerance ||
				Math.Abs(previous.Width - current.Width) > dynamicTolerance ||
				Math.Abs(previous.Height - current.Height) > dynamicTolerance;
		}

		private static PointF[] CloneKeypoints(PointF[] keypoints) =>
			keypoints.Length == 0 ? Array.Empty<PointF>() : (PointF[])keypoints.Clone();
	}
}
