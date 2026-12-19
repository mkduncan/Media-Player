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
				var sampleUiaLog = Path.Combine(tempDir, "uia.log");
				var outFile = Path.Combine(tempDir, "notes.md");
				const string relUrl = "https://github.com/mkduncan/Media-Player/actions/runs/11111111111";
				const string mainUrl = "https://github.com/mkduncan/Media-Player/actions/runs/22222222222";

				File.WriteAllText(sampleChangelog, @"# Changelog

## [1.4.0] - 2026-12-11

### Added
- Automated UIA and coverage report.
");
				File.WriteAllText(sampleUiaLog, @"2026-12-18 02:00:01.000 [UIA] S1_PASS=True EXIT=0 USER_VER=7 SETTINGS_VER=9 RESUME=True CONSENT=False FACE_ON=False MODELS_COUNT=0 UIA_CHECKED=27 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 PIC_SOUND_UIA=21 PIC_SOUND_FOCUS=21 SEEK_SLIDER=True SEEK_PATTERNS=ValuePatternIdentifiers.Pattern
2026-12-18 02:00:02.000 [UIA] S2_PASS=True EXIT=0 UIA_CHECKED=27 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 MEDIA_ADD=1 SUBJ_DECLINE=0 SUBJ_SCAN=2 HAS_MPDP=True DPAPI_PREFIX=4D50445001000000 MODELS=a.onnx,b.onnx MEDIA_AFTER_CLEAR_PL=0 SUBJ_AFTER_CLEAR_PL=2 SUBJ_AFTER_CLEAR_FACE=0 VFS_AFTER_CLEAR_FACE=0
2026-12-18 02:00:03.000 [UIA] S3_HC_PASS=True EXIT=0 UIA_CHECKED=27 UIA_UNNAMED=0 SEEK_SLIDER=True FOCUS_VERIFIED=18 FOCUS_TOTAL=18
2026-12-18 02:00:04.000 [UIA] S4_CHAP_PASS=True EXIT=0 UIA_CHECKED=27 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 CHAPTERS_COUNT=3 CHAPTER_LIST_OK=True CHAPTER_NEXT_OK=True CHAPTER_PREV_OK=True
2026-12-18 02:00:04.001 [UIA] ALL_UIA_CHECKS_PASSED=True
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
				psi.ArgumentList.Add("-UiaLogPath");
				psi.ArgumentList.Add(sampleUiaLog);
				psi.ArgumentList.Add("-TestSummary");
				psi.ArgumentList.Add("555/555 passed (0 skipped)");
				psi.ArgumentList.Add("-CoverageSummary");
				psi.ArgumentList.Add("Coverage summary (solution): Lines 78.17% (13639/17447), Branches 66.24% (5938/8964)");
				psi.ArgumentList.Add("-MutationSummary");
				psi.ArgumentList.Add("Mutation testing (report-only, 12 files): 82.50% (1650/2000 detected; `PlaylistDatabase.cs` 78.00% (780/1000))");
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
				Assert.Contains("4 sessions:", notes);
				Assert.Contains("schema v7 / settings v9", notes);
				Assert.Contains("27 named focusable main-window controls", notes);
				Assert.Contains("21 named focusable controls and focus confirmed on 21/21", notes);
				Assert.Contains("a forced high-contrast session (27 focusable controls, 0 unnamed, focus confirmed on 18/18 controls)", notes);
				Assert.Contains("3 chapters exercised via keyboard list/next/previous", notes);
				Assert.Contains("555/555 passed (0 skipped)", notes);
				Assert.Contains("Coverage summary (solution): Lines 78.17%", notes);
				Assert.Contains("Mutation testing (report-only, 12 files): 82.50%", notes);
				Assert.Contains("Coverlet Cobertura coverage report", notes);
				Assert.DoesNotContain("Windows High Contrast session", notes);
				Assert.DoesNotContain("19 named focusable controls", notes);
				Assert.DoesNotContain("1.7.0 shortcuts verified", notes);
				Assert.DoesNotContain("deinterlace cycle", notes);
				Assert.DoesNotContain("bookmarks workflow", notes);

				// Verify -UiaVerifiedInRelease without -UiaLogPath fails loudly instead of inventing counts.
				var missingLogPsi = new ProcessStartInfo
				{
					FileName = "powershell",
					UseShellExecute = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					CreateNoWindow = true
				};
				missingLogPsi.ArgumentList.Add("-NoProfile");
				missingLogPsi.ArgumentList.Add("-ExecutionPolicy");
				missingLogPsi.ArgumentList.Add("Bypass");
				missingLogPsi.ArgumentList.Add("-File");
				missingLogPsi.ArgumentList.Add(scriptPath);
				missingLogPsi.ArgumentList.Add("-Version");
				missingLogPsi.ArgumentList.Add("1.4.0");
				missingLogPsi.ArgumentList.Add("-ChangelogPath");
				missingLogPsi.ArgumentList.Add(sampleChangelog);
				missingLogPsi.ArgumentList.Add("-CiRunUrl");
				missingLogPsi.ArgumentList.Add(relUrl);
				missingLogPsi.ArgumentList.Add("-UiaVerifiedInRelease");
				using var missingLogProc = Process.Start(missingLogPsi)!;
				missingLogProc.StandardOutput.ReadToEnd();
				missingLogProc.StandardError.ReadToEnd();
				Assert.True(missingLogProc.WaitForExit(30_000));
				Assert.NotEqual(0, missingLogProc.ExitCode);

				// Verify Format-MutationReleaseSummary.ps1 aggregates reports and highlights PlaylistDatabase.cs.
				var mutRoot = Path.Combine(tempDir, "mut");
				Directory.CreateDirectory(mutRoot);
				File.WriteAllText(Path.Combine(mutRoot, "mutation-report.json"), """
				{
				  "files": {
				    "src/PlaylistDatabase.cs": {
				      "mutants": [
				        { "status": "Killed" },
				        { "status": "Killed" },
				        { "status": "Timeout" },
				        { "status": "Survived" }
				      ]
				    },
				    "src/Other.cs": {
				      "mutants": [
				        { "status": "Killed" },
				        { "status": "NoCoverage" },
				        { "status": "Ignored" }
				      ]
				    }
				  }
				}
				""");
				var fmtScript = Path.Combine(repoRoot, "tools", "Format-MutationReleaseSummary.ps1");
				var fmtPsi = new ProcessStartInfo
				{
					FileName = "powershell",
					UseShellExecute = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					CreateNoWindow = true
				};
				fmtPsi.ArgumentList.Add("-NoProfile");
				fmtPsi.ArgumentList.Add("-ExecutionPolicy");
				fmtPsi.ArgumentList.Add("Bypass");
				fmtPsi.ArgumentList.Add("-File");
				fmtPsi.ArgumentList.Add(fmtScript);
				fmtPsi.ArgumentList.Add("-ArtifactsRoot");
				fmtPsi.ArgumentList.Add(mutRoot);
				fmtPsi.ArgumentList.Add("-RunUrl");
				fmtPsi.ArgumentList.Add("https://example.invalid/mut/9");
				using var fmtProc = Process.Start(fmtPsi)!;
				var fmtOut = fmtProc.StandardOutput.ReadToEnd();
				var fmtErr = fmtProc.StandardError.ReadToEnd();
				Assert.True(fmtProc.WaitForExit(30_000));
				Assert.True(fmtProc.ExitCode == 0, $"Format-MutationReleaseSummary failed: {fmtErr}");
				Assert.Contains("2 files): 50.00% killed (3/6, 1 timeouts; 66.67% detected, 4/6; `PlaylistDatabase.cs` 50.00% killed (2/4, 1 timeouts; 75.00% detected, 3/4)) (https://example.invalid/mut/9)", fmtOut);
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

		[Fact]
		public void ReleaseNotesTextGate_RejectsControlCharsMojibakeInvalidUtf8AndFailedCitedRuns()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Test-ReleaseNotesText.ps1");
			Assert.True(File.Exists(scriptPath), $"Script not found at {scriptPath}");

			var tempDir = Path.Combine(Path.GetTempPath(), $"ReleaseNotesGateTest_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var statusMapPath = Path.Combine(tempDir, "runs.json");
				File.WriteAllText(statusMapPath, """
				{
				  "50320647818": "completed/success",
				  "50277545209": "completed/failure",
				  "50327461706": "in_progress/"
				}
				""", new System.Text.UTF8Encoding(false));

				(int ExitCode, string Output) RunGate(string filePath, bool checkRuns = false)
				{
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
					psi.ArgumentList.Add("-Path");
					psi.ArgumentList.Add(filePath);
					if (checkRuns)
					{
						psi.ArgumentList.Add("-CheckCitedRuns");
						psi.ArgumentList.Add("-RunStatusJsonPath");
						psi.ArgumentList.Add(statusMapPath);
						psi.ArgumentList.Add("-CurrentRunId");
						psi.ArgumentList.Add("50327461706");
					}
					using var proc = Process.Start(psi)!;
					var stdout = proc.StandardOutput.ReadToEnd();
					var stderr = proc.StandardError.ReadToEnd();
					Assert.True(proc.WaitForExit(30_000), "Test-ReleaseNotesText.ps1 timed out.");
					return (proc.ExitCode, stdout + "\n" + stderr);
				}

				var utf8 = new System.Text.UTF8Encoding(false);
				var cleanPath = Path.Combine(tempDir, "clean.md");
				File.WriteAllText(cleanPath, "Release 1.8.1 \u2014 verified in CI 50320647818 and https://github.com/mkduncan/Media-Player/actions/runs/50327461706.\n", utf8);
				var clean = RunGate(cleanPath, checkRuns: true);
				Assert.True(clean.ExitCode == 0, $"Expected clean notes to pass: {clean.Output}");
				Assert.Contains("RELEASE_NOTES_TEXT_OK=True", clean.Output, StringComparison.Ordinal);

				foreach (var (name, content) in new[]
				{
					("vtab", "In \u000B1.7.0 notes.\n"),
					("nul", "Commit \07d39ac.\n"),
					("tab", "See \ttools/script.ps1.\n"),
					("esc", "Ansi \u001B[31mred.\n"),
					("caret-nul", "Commit ^@7d39ac.\n"),
					("replacement", "Broken \uFFFD char.\n"),
					("mojibake-emdash", "Bad \u00E2\u20AC\u2014 dash.\n"),
					("empty", "   \n")
				})
				{
					var badPath = Path.Combine(tempDir, $"bad-{name}.md");
					File.WriteAllText(badPath, content, utf8);
					var res = RunGate(badPath);
					Assert.True(res.ExitCode != 0, $"Expected '{name}' to be rejected, got exit 0: {res.Output}");
				}

				var invalidUtf8 = Path.Combine(tempDir, "bad-utf8.md");
				File.WriteAllBytes(invalidUtf8, new byte[] { 0x48, 0x69, 0xFF, 0xFE, 0x0A });
				Assert.NotEqual(0, RunGate(invalidUtf8).ExitCode);

				var badUrlRun = Path.Combine(tempDir, "bad-url-run.md");
				File.WriteAllText(badUrlRun, "See https://github.com/mkduncan/Media-Player/actions/runs/50277545209\n", utf8);
				Assert.NotEqual(0, RunGate(badUrlRun, checkRuns: true).ExitCode);

				var badBareRun = Path.Combine(tempDir, "bad-bare-run.md");
				File.WriteAllText(badBareRun, "Verified in run `50277545209`.\n", utf8);
				Assert.NotEqual(0, RunGate(badBareRun, checkRuns: true).ExitCode);

				var unknownRun = Path.Combine(tempDir, "unknown-run.md");
				File.WriteAllText(unknownRun, "Verified in run 99999999999.\n", utf8);
				Assert.NotEqual(0, RunGate(unknownRun, checkRuns: true).ExitCode);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void GetReleaseNotesScript_DescribesActualS4StepsAndZipChecksumVerification()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Get-ReleaseNotes.ps1");
			var tempDir = Path.Combine(Path.GetTempPath(), $"ReleaseNotesV19Test_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var sampleChangelog = Path.Combine(tempDir, "CHANGELOG.md");
				var sampleUiaLog = Path.Combine(tempDir, "uia.log");
				var outFile = Path.Combine(tempDir, "notes.md");

				File.WriteAllText(sampleChangelog, @"# Changelog

## [1.9.1] - 2026-12-19

### Fixed
- Notes generator accuracy.
");
				File.WriteAllText(sampleUiaLog, @"2026-12-19 02:00:01.000 [UIA] S1_PASS=True EXIT=0 USER_VER=7 SETTINGS_VER=9 RESUME=True CONSENT=False FACE_ON=False MODELS_COUNT=0 UIA_CHECKED=18 UIA_EXCLUDED=4 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 PIC_SOUND_UIA=22 PIC_SOUND_FOCUS=22 PIC_SOUND_TAB_160=True PLAYBACK_SUBMENUS_OK=True SEEK_SLIDER=True SEEK_PATTERNS=ValuePatternIdentifiers.Pattern
2026-12-19 02:00:02.000 [UIA] S2_PASS=True EXIT=0 UIA_CHECKED=18 UIA_EXCLUDED=4 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18
2026-12-19 02:00:03.000 [UIA] S3_HC_PASS=True EXIT=0 UIA_CHECKED=18 UIA_EXCLUDED=4 UIA_UNNAMED=0 SEEK_SLIDER=True FOCUS_VERIFIED=18 FOCUS_TOTAL=18
2026-12-19 02:00:04.000 [UIA] S4_CHAP_PASS=True EXIT=0 UIA_CHECKED=18 UIA_EXCLUDED=4 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 CHAPTERS_COUNT=3 CHAPTER_LIST_OK=True CHAPTER_NEXT_OK=True CHAPTER_PREV_OK=True CHAP_FOCUS_ASSERTED=True TOOLS_170_KB_OK=True DEINTERLACE_KB_OK=True BOOKMARKS_KB_OK=True BOOKMARK_NAV_KB_OK=True
2026-12-19 02:00:04.001 [UIA] ALL_UIA_CHECKS_PASSED=True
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
				psi.ArgumentList.Add("1.9.1");
				psi.ArgumentList.Add("-ChangelogPath");
				psi.ArgumentList.Add(sampleChangelog);
				psi.ArgumentList.Add("-CiRunUrl");
				psi.ArgumentList.Add("https://github.com/mkduncan/Media-Player/actions/runs/11111111111");
				psi.ArgumentList.Add("-MainCiRunUrl");
				psi.ArgumentList.Add("https://github.com/mkduncan/Media-Player/actions/runs/22222222222");
				psi.ArgumentList.Add("-UiaVerifiedInRelease");
				psi.ArgumentList.Add("-UiaLogPath");
				psi.ArgumentList.Add(sampleUiaLog);
				psi.ArgumentList.Add("-OutFile");
				psi.ArgumentList.Add(outFile);

				using var proc = Process.Start(psi)!;
				var stdout = proc.StandardOutput.ReadToEnd();
				var stderr = proc.StandardError.ReadToEnd();
				Assert.True(proc.WaitForExit(30_000), "Get-ReleaseNotes.ps1 timed out.");
				Assert.True(proc.ExitCode == 0, $"Get-ReleaseNotes.ps1 failed ({proc.ExitCode}): {stderr} {stdout}");

				var notes = File.ReadAllText(outFile);
				Assert.Contains("4 excluded", notes);
				Assert.Contains("Tab order verified", notes);
				Assert.Contains("`Playback` menu and submenus verified by keyboard", notes);
				Assert.Contains("with focused-item assertions", notes);
				Assert.Contains("delay (`G`/`H`/`Shift+D`), A-B repeat (`Shift+A`/`Shift+B`/`Shift+C`), and frame step (`E`) keyboard shortcuts verified", notes);
				Assert.Contains("deinterlace cycle (`D`) verified", notes);
				Assert.Contains("bookmarks workflow (`Ctrl+D`, `Bookmarks` submenu, `Shift+F2`/`F2` navigation, `Ctrl+Shift+B`) verified", notes);
				Assert.Contains("SHA-256 verification against `SHA256SUMS.txt`", notes);
				Assert.DoesNotContain("1.7.0 shortcuts verified", notes);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void ReleaseZipChecksumGate_VerifiesValidZipAndRejectsCorruptedZip()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Test-ReleaseZipChecksum.ps1");
			Assert.True(File.Exists(scriptPath), $"Script not found at {scriptPath}");

			var tempDir = Path.Combine(Path.GetTempPath(), $"ZipChecksumGateTest_{Guid.NewGuid():N}");
			var srcDir = Path.Combine(tempDir, "payload");
			Directory.CreateDirectory(srcDir);
			try
			{
				File.WriteAllText(Path.Combine(srcDir, "hello.txt"), "release checksum payload");
				var zipPath = Path.Combine(tempDir, "MediaPlayer-test-win-x64.zip");
				System.IO.Compression.ZipFile.CreateFromDirectory(srcDir, zipPath);
				var originalZipBytes = File.ReadAllBytes(zipPath);
				var validHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(originalZipBytes)).ToLowerInvariant();
				var sumsPath = Path.Combine(tempDir, "SHA256SUMS.txt");
				var utf8 = new System.Text.UTF8Encoding(false);
				File.WriteAllText(sumsPath, $"{validHash}  MediaPlayer-test-win-x64.zip\n", utf8);

				(int ExitCode, string Output) RunGate(string z, string s)
				{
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
					psi.ArgumentList.Add("-ZipPath");
					psi.ArgumentList.Add(z);
					psi.ArgumentList.Add("-ChecksumsPath");
					psi.ArgumentList.Add(s);
					using var proc = Process.Start(psi)!;
					var stdout = proc.StandardOutput.ReadToEnd();
					var stderr = proc.StandardError.ReadToEnd();
					Assert.True(proc.WaitForExit(30_000), "Test-ReleaseZipChecksum.ps1 timed out.");
					return (proc.ExitCode, stdout + "\n" + stderr);
				}

				var ok = RunGate(zipPath, sumsPath);
				Assert.True(ok.ExitCode == 0, $"Expected valid zip to pass: {ok.Output}");
				Assert.Contains("ZIP_CHECKSUM_VERIFIED=True", ok.Output, StringComparison.Ordinal);

				// Flip 1 byte in zip -> must fail
				var corruptBytes = (byte[])originalZipBytes.Clone();
				corruptBytes[^1] ^= 0xFF;
				File.WriteAllBytes(zipPath, corruptBytes);
				var corrupt = RunGate(zipPath, sumsPath);
				Assert.NotEqual(0, corrupt.ExitCode);
				Assert.Contains("mismatch", corrupt.Output, StringComparison.OrdinalIgnoreCase);

				// Restore zip, wrong filename in SHA256SUMS.txt -> must fail
				File.WriteAllBytes(zipPath, originalZipBytes);
				File.WriteAllText(sumsPath, $"{validHash}  WrongName.zip\n", utf8);
				Assert.NotEqual(0, RunGate(zipPath, sumsPath).ExitCode);

				// Malformed SHA256SUMS.txt -> must fail
				File.WriteAllText(sumsPath, "not-a-sha256-line\n", utf8);
				Assert.NotEqual(0, RunGate(zipPath, sumsPath).ExitCode);

				// Missing zip -> must fail
				File.Delete(zipPath);
				File.WriteAllText(sumsPath, $"{validHash}  MediaPlayer-test-win-x64.zip\n", utf8);
				Assert.NotEqual(0, RunGate(zipPath, sumsPath).ExitCode);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void AllPublishedReleaseNotesGate_PassesCleanSetAndRejectsCorruptOrEmptySet()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Test-AllPublishedReleaseNotes.ps1");
			Assert.True(File.Exists(scriptPath), $"Script not found at {scriptPath}");

			var tempDir = Path.Combine(Path.GetTempPath(), $"AllRelNotesGateTest_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var utf8 = new System.Text.UTF8Encoding(false);
				(int ExitCode, string Output) RunGate(string jsonPath, int minCount)
				{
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
					psi.ArgumentList.Add("-ReleasesJsonPath");
					psi.ArgumentList.Add(jsonPath);
					psi.ArgumentList.Add("-MinExpectedCount");
					psi.ArgumentList.Add(minCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
					using var proc = Process.Start(psi)!;
					var stdout = proc.StandardOutput.ReadToEnd();
					var stderr = proc.StandardError.ReadToEnd();
					Assert.True(proc.WaitForExit(30_000), "Test-AllPublishedReleaseNotes.ps1 timed out.");
					return (proc.ExitCode, stdout + "\n" + stderr);
				}

				var cleanJson = Path.Combine(tempDir, "clean.json");
				File.WriteAllText(cleanJson, "[{\"tag_name\":\"v1.0.0\",\"published_at\":\"2026-12-01T00:00:00Z\",\"draft\":false,\"body\":\"Clean release one.\\n\"},{\"tag_name\":\"v1.1.0\",\"published_at\":\"2026-12-02T00:00:00Z\",\"draft\":false,\"body\":\"Clean release two \\u2014 verified.\\n\"},{\"tag_name\":\"v1.2.0-draft\",\"published_at\":\"2026-12-03T00:00:00Z\",\"draft\":true,\"body\":\"Draft with \\u000B ctrl char ignored.\\n\"}]", utf8);
				var ok = RunGate(cleanJson, 2);
				Assert.True(ok.ExitCode == 0, $"Expected clean published set to pass: {ok.Output}");
				Assert.Contains("ALL_PUBLISHED_RELEASE_NOTES_OK=True checked=2 failed=0", ok.Output, StringComparison.Ordinal);

				var vtabJson = Path.Combine(tempDir, "vtab.json");
				File.WriteAllText(vtabJson, "[{\"tag_name\":\"v1.0.0\",\"published_at\":\"2026-12-01T00:00:00Z\",\"draft\":false,\"body\":\"Bad \\u000B1.7.0 notes.\\n\"}]", utf8);
				Assert.NotEqual(0, RunGate(vtabJson, 1).ExitCode);

				var caretJson = Path.Combine(tempDir, "caret.json");
				File.WriteAllText(caretJson, "[{\"tag_name\":\"v1.0.0\",\"published_at\":\"2026-12-01T00:00:00Z\",\"draft\":false,\"body\":\"Bad ^@7d39ac ref.\\n\"}]", utf8);
				Assert.NotEqual(0, RunGate(caretJson, 1).ExitCode);

				var emptyJson = Path.Combine(tempDir, "empty.json");
				File.WriteAllText(emptyJson, "[]", utf8);
				Assert.NotEqual(0, RunGate(emptyJson, 1).ExitCode);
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
