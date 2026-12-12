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
				Assert.DoesNotContain("-UiaVerifiedInRelease", notes);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void GetReleaseNotesScript_WithMainCiAndUiaFlags_ListsAllReleaseWorkflowChecks()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Get-ReleaseNotes.ps1");
			var tempDir = Path.Combine(Path.GetTempPath(), $"ReleaseNotesFullTest_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var sampleChangelog = Path.Combine(tempDir, "CHANGELOG.md");
				var outFile = Path.Combine(tempDir, "notes.md");
				const string relUrl = "https://github.com/mkduncan/Media-Player/actions/runs/11111111111";
				const string mainUrl = "https://github.com/mkduncan/Media-Player/actions/runs/22222222222";

				File.WriteAllText(sampleChangelog, @"# Changelog

## [1.4.0] - 2026-12-11

### Added
- Automated UIA and coverage report.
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
				psi.ArgumentList.Add("1.4.0");
				psi.ArgumentList.Add("-ChangelogPath");
				psi.ArgumentList.Add(sampleChangelog);
				psi.ArgumentList.Add("-CiRunUrl");
				psi.ArgumentList.Add(relUrl);
				psi.ArgumentList.Add("-MainCiRunUrl");
				psi.ArgumentList.Add(mainUrl);
				psi.ArgumentList.Add("-UiaVerifiedInRelease");
				psi.ArgumentList.Add("-TestSummary");
				psi.ArgumentList.Add("555/555 passed (0 skipped)");
				psi.ArgumentList.Add("-CoverageSummary");
				psi.ArgumentList.Add("Coverage summary (solution): Lines 78.17% (13639/17447), Branches 66.24% (5938/8964)");
				psi.ArgumentList.Add("-OutFile");
				psi.ArgumentList.Add(outFile);

				using var proc = Process.Start(psi)!;
				var stdout = proc.StandardOutput.ReadToEnd();
				var stderr = proc.StandardError.ReadToEnd();
				Assert.True(proc.WaitForExit(30_000), "Get-ReleaseNotes.ps1 timed out.");
				Assert.True(proc.ExitCode == 0, $"Get-ReleaseNotes.ps1 failed ({proc.ExitCode}): {stderr} {stdout}");

				var notes = File.ReadAllText(outFile);
				Assert.Contains(relUrl, notes);
				Assert.Contains(mainUrl, notes);
				Assert.Contains("Clean-profile Windows UI Automation check", notes);
				Assert.Contains("3 sessions:", notes);
				Assert.Contains("schema v5 / settings v6", notes);
				Assert.Contains("Picture & Sound", notes);
				Assert.Contains("a forced high-contrast session", notes);
				Assert.Contains("focus landing on 5 interactive controls", notes);
				Assert.Contains("555/555 passed (0 skipped)", notes);
				Assert.Contains("Coverage summary (solution): Lines 78.17%", notes);
				Assert.Contains("Coverlet Cobertura coverage report", notes);
				Assert.DoesNotContain("2 sessions: schema/settings v4", notes);
				Assert.DoesNotContain("Windows High Contrast session", notes);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void WriteCoverageSummaryScript_ParsesCoberturaXmlAndFailsWhenMissing()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Write-CoverageSummary.ps1");
			Assert.True(File.Exists(scriptPath), $"Script not found at {scriptPath}");

			var tempDir = Path.Combine(Path.GetTempPath(), $"CovSummaryTest_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var coberturaPath = Path.Combine(tempDir, "coverage.cobertura.xml");
				File.WriteAllText(coberturaPath, @"<?xml version=""1.0"" encoding=""utf-8""?>
<coverage line-rate=""0.75"" branch-rate=""0.60"" lines-covered=""150"" lines-valid=""200"" branches-covered=""60"" branches-valid=""100"">
  <packages>
    <package name=""MediaPlayer"" line-rate=""0.75"" branch-rate=""0.60"">
      <classes>
        <class name=""MediaPlayer.Demo"" filename=""C:\src\Demo.cs"">
          <lines>
            <line number=""1"" hits=""1"" condition-coverage=""50% (1/2)"" />
            <line number=""2"" hits=""0"" condition-coverage=""0% (0/2)"" />
          </lines>
        </class>
      </classes>
    </package>
  </packages>
</coverage>");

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
				psi.ArgumentList.Add("-ResultsDirectory");
				psi.ArgumentList.Add(tempDir);

				using (var proc = Process.Start(psi)!)
				{
					var stdout = proc.StandardOutput.ReadToEnd();
					var stderr = proc.StandardError.ReadToEnd();
					Assert.True(proc.WaitForExit(30_000), "Write-CoverageSummary.ps1 timed out.");
					Assert.True(proc.ExitCode == 0, $"Write-CoverageSummary.ps1 failed ({proc.ExitCode}): {stderr} {stdout}");
					Assert.Contains("Lines 75.00% (150/200), Branches 60.00% (60/100)", stdout, StringComparison.Ordinal);
					Assert.Contains("Demo.cs", stdout, StringComparison.Ordinal);
				}

				var missingPsi = new ProcessStartInfo
				{
					FileName = "powershell",
					UseShellExecute = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					CreateNoWindow = true
				};
				missingPsi.ArgumentList.Add("-NoProfile");
				missingPsi.ArgumentList.Add("-ExecutionPolicy");
				missingPsi.ArgumentList.Add("Bypass");
				missingPsi.ArgumentList.Add("-File");
				missingPsi.ArgumentList.Add(scriptPath);
				missingPsi.ArgumentList.Add("-ResultsDirectory");
				missingPsi.ArgumentList.Add(Path.Combine(tempDir, "missing"));

				using var missingProc = Process.Start(missingPsi)!;
				missingProc.StandardOutput.ReadToEnd();
				missingProc.StandardError.ReadToEnd();
				Assert.True(missingProc.WaitForExit(30_000));
				Assert.NotEqual(0, missingProc.ExitCode);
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
