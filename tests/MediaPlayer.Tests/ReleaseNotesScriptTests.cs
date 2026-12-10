using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class ReleaseNotesScriptTests
	{
		[Fact]
		public void GetReleaseNotesScript_RewritesRelativeLinksAndIncludesExactChecksumSnippet()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Get-ReleaseNotes.ps1");
			Assert.True(File.Exists(scriptPath), $"Script not found at {scriptPath}");

			var tempDir = Path.Combine(Path.GetTempPath(), $"ReleaseNotesTest_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var sampleChangelog = Path.Combine(tempDir, "CHANGELOG.md");
				var outFile = Path.Combine(tempDir, "notes.md");

				File.WriteAllText(sampleChangelog, @"# Changelog

## [1.2.0] - 2026-12-06

### Added
- Improved `2×2` tiling and `±1` bucket accuracy; see [accessibility](docs/accessibility.md) and [face analysis](docs/face-analysis.md#section) and [external](https://example.com/ok) and [anchor](#local).

[1.2.0]: https://github.com/mkduncan/Media-Player/compare/v1.1.0...v1.2.0
");

				var psi = new ProcessStartInfo
				{
					FileName = "powershell",
					UseShellExecute = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					CreateNoWindow = true
				};
				psi.ArgumentList.Add("-NoProfile");
				psi.ArgumentList.Add("-ExecutionPolicy");
				psi.ArgumentList.Add("Bypass");
				psi.ArgumentList.Add("-File");
				psi.ArgumentList.Add(scriptPath);
				psi.ArgumentList.Add("-Version");
				psi.ArgumentList.Add("1.2.0");
				psi.ArgumentList.Add("-ChangelogPath");
				psi.ArgumentList.Add(sampleChangelog);
				psi.ArgumentList.Add("-OutFile");
				psi.ArgumentList.Add(outFile);

				using var proc = Process.Start(psi)!;
				var stdout = proc.StandardOutput.ReadToEnd();
				var stderr = proc.StandardError.ReadToEnd();
				Assert.True(proc.WaitForExit(30_000), "Get-ReleaseNotes.ps1 timed out.");
				Assert.True(proc.ExitCode == 0, $"Get-ReleaseNotes.ps1 failed ({proc.ExitCode}): {stderr} {stdout}");

				var notes = File.ReadAllText(outFile);
				Assert.Contains("2×2", notes);
				Assert.Contains("±1", notes);
				Assert.DoesNotContain("Ã—", notes);
				Assert.Contains("https://github.com/mkduncan/Media-Player/blob/v1.2.0/docs/accessibility.md", notes);
				Assert.Contains("https://github.com/mkduncan/Media-Player/blob/v1.2.0/docs/face-analysis.md#section", notes);
				Assert.Contains("(https://example.com/ok)", notes);
				Assert.Contains("(#local)", notes);
				Assert.DoesNotContain("[1.2.0]: https://github.com/mkduncan/Media-Player/compare/", notes);
				Assert.Contains("$actual = (Get-FileHash .\\MediaPlayer-1.2.0-win-x64.zip -Algorithm SHA256).Hash.ToLowerInvariant()", notes);
				Assert.Contains("$expected = (Get-Content .\\SHA256SUMS.txt).Split()[0]", notes);
				Assert.Contains("Checksum OK", notes);
				Assert.Contains("face_detection_yunet_2023mar.onnx", notes);
				Assert.DoesNotContain("### Build and Verification", notes);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void GetReleaseNotesScript_WithCiRunUrl_IncludesBuildAndVerificationLink()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Get-ReleaseNotes.ps1");
			var tempDir = Path.Combine(Path.GetTempPath(), $"ReleaseNotesCiTest_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var sampleChangelog = Path.Combine(tempDir, "CHANGELOG.md");
				var outFile = Path.Combine(tempDir, "notes.md");
				const string runUrl = "https://github.com/mkduncan/Media-Player/actions/runs/99999999999";

				File.WriteAllText(sampleChangelog, @"# Changelog

## [1.3.2] - 2026-12-08

### Added
- Verified CI build.
");

				var psi = new ProcessStartInfo
				{
					FileName = "powershell",
					UseShellExecute = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					CreateNoWindow = true
				};
				psi.ArgumentList.Add("-NoProfile");
				psi.ArgumentList.Add("-ExecutionPolicy");
				psi.ArgumentList.Add("Bypass");
				psi.ArgumentList.Add("-File");
				psi.ArgumentList.Add(scriptPath);
				psi.ArgumentList.Add("-Version");
				psi.ArgumentList.Add("1.3.2");
				psi.ArgumentList.Add("-ChangelogPath");
				psi.ArgumentList.Add(sampleChangelog);
				psi.ArgumentList.Add("-CiRunUrl");
				psi.ArgumentList.Add(runUrl);
				psi.ArgumentList.Add("-OutFile");
				psi.ArgumentList.Add(outFile);

				using var proc = Process.Start(psi)!;
				var stdout = proc.StandardOutput.ReadToEnd();
				var stderr = proc.StandardError.ReadToEnd();
				Assert.True(proc.WaitForExit(30_000), "Get-ReleaseNotes.ps1 timed out.");
				Assert.True(proc.ExitCode == 0, $"Get-ReleaseNotes.ps1 failed ({proc.ExitCode}): {stderr} {stdout}");

				var notes = File.ReadAllText(outFile);
				Assert.Contains("### Build and Verification", notes);
				Assert.Contains(runUrl, notes);
				Assert.Contains("SLSA build-provenance attestation", notes);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		private static string FindRepoRoot()
		{
			var dir = new DirectoryInfo(AppContext.BaseDirectory);
			while (dir != null)
			{
				if (File.Exists(Path.Combine(dir.FullName, "MediaPlayer.sln")))
				{
					return dir.FullName;
				}
				dir = dir.Parent;
			}
			throw new DirectoryNotFoundException("Could not locate repository root containing MediaPlayer.sln.");
		}
	}
}
