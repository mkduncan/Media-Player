using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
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

				var utf8 = new System.Text.UTF8Encoding(false);
				var cases = new List<(string Id, string ScriptPath, System.Collections.Generic.Dictionary<string, object> Params)>();

				var cleanPath = Path.Combine(tempDir, "clean.md");
				File.WriteAllText(cleanPath, "Release 1.8.1 \u2014 verified in CI 50320647818 and https://github.com/mkduncan/Media-Player/actions/runs/50327461706.\n", utf8);
				cases.Add(("clean", scriptPath, new()
				{
					["Path"] = cleanPath,
					["CheckCitedRuns"] = true,
					["RunStatusJsonPath"] = statusMapPath,
					["CurrentRunId"] = "50327461706"
				}));

				var badCases = new[]
				{
					("vtab", "In \u000B1.7.0 notes.\n"),
					("nul", "Commit \07d39ac.\n"),
					("tab", "See \ttools/script.ps1.\n"),
					("esc", "Ansi \u001B[31mred.\n"),
					("caret-nul", "Commit ^@7d39ac.\n"),
					("replacement", "Broken \uFFFD char.\n"),
					("mojibake-emdash", "Bad \u00E2\u20AC\u2014 dash.\n"),
					("empty", "   \n")
				};
				foreach (var (name, content) in badCases)
				{
					var badPath = Path.Combine(tempDir, $"bad-{name}.md");
					File.WriteAllText(badPath, content, utf8);
					cases.Add((name, scriptPath, new() { ["Path"] = badPath }));
				}

				var invalidUtf8 = Path.Combine(tempDir, "bad-utf8.md");
				File.WriteAllBytes(invalidUtf8, new byte[] { 0x48, 0x69, 0xFF, 0xFE, 0x0A });
				cases.Add(("bad-utf8", scriptPath, new() { ["Path"] = invalidUtf8 }));

				var badUrlRun = Path.Combine(tempDir, "bad-url-run.md");
				File.WriteAllText(badUrlRun, "See https://github.com/mkduncan/Media-Player/actions/runs/50277545209\n", utf8);
				cases.Add(("bad-url-run", scriptPath, new()
				{
					["Path"] = badUrlRun,
					["CheckCitedRuns"] = true,
					["RunStatusJsonPath"] = statusMapPath,
					["CurrentRunId"] = "50327461706"
				}));

				var badBareRun = Path.Combine(tempDir, "bad-bare-run.md");
				File.WriteAllText(badBareRun, "Verified in run `50277545209`.\n", utf8);
				cases.Add(("bad-bare-run", scriptPath, new()
				{
					["Path"] = badBareRun,
					["CheckCitedRuns"] = true,
					["RunStatusJsonPath"] = statusMapPath,
					["CurrentRunId"] = "50327461706"
				}));

				var unknownRun = Path.Combine(tempDir, "unknown-run.md");
				File.WriteAllText(unknownRun, "Verified in run 99999999999.\n", utf8);
				cases.Add(("unknown-run", scriptPath, new()
				{
					["Path"] = unknownRun,
					["CheckCitedRuns"] = true,
					["RunStatusJsonPath"] = statusMapPath,
					["CurrentRunId"] = "50327461706"
				}));

				var results = RunPowerShellBatch(tempDir, cases);
				Assert.Equal(13, results.Count);
				Assert.True(results["clean"].Passed, $"Expected clean notes to pass: {results["clean"].Output}");
				Assert.Contains("RELEASE_NOTES_TEXT_OK=True", results["clean"].Output, StringComparison.Ordinal);

				foreach (var (name, _) in badCases)
				{
					Assert.False(results[name].Passed, $"Expected '{name}' to be rejected, got pass: {results[name].Output}");
				}
				Assert.False(results["bad-utf8"].Passed, $"Expected 'bad-utf8' to be rejected: {results["bad-utf8"].Output}");
				Assert.False(results["bad-url-run"].Passed, $"Expected 'bad-url-run' to be rejected: {results["bad-url-run"].Output}");
				Assert.False(results["bad-bare-run"].Passed, $"Expected 'bad-bare-run' to be rejected: {results["bad-bare-run"].Output}");
				Assert.False(results["unknown-run"].Passed, $"Expected 'unknown-run' to be rejected: {results["unknown-run"].Output}");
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
2026-12-19 02:00:04.000 [UIA] S4_CHAP_PASS=True EXIT=0 UIA_CHECKED=18 UIA_EXCLUDED=4 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 CHAPTERS_COUNT=3 CHAPTER_LIST_OK=True CHAPTER_NEXT_OK=True CHAPTER_PREV_OK=True CHAP_FOCUS_ASSERTED=True TOOLS_170_KB_OK=True DEINTERLACE_KB_OK=True BOOKMARKS_KB_OK=True BOOKMARK_NAV_KB_OK=True SEEK_BM_UIA_OK=True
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
				Assert.Contains("bookmarks workflow (`Ctrl+D`, `Bookmarks` submenu, `Shift+F2`/`F2` navigation with `Seek` slider UIA bookmark description, `Ctrl+Shift+B`) verified", notes);
				Assert.Contains("SHA-256 verification against `SHA256SUMS.txt`", notes);
				Assert.DoesNotContain("1.7.0 shortcuts verified", notes);

				File.WriteAllText(sampleUiaLog, File.ReadAllText(sampleUiaLog)
					.Replace("PLAYBACK_SUBMENUS_OK=True", "PLAYBACK_SUBMENUS_OK=True COL_REORDER_KB_OK=True VOLUME_UIA_OK=True")
					.Replace("SEEK_BM_UIA_OK=True", "SEEK_BM_UIA_OK=True BM_ANNOUNCE_UIA_OK=True SEEK_BM_TICKS_UIA_OK=True SEEK_BM_TICKS_CONTRAST=5.42")
					.Replace("ALL_UIA_CHECKS_PASSED=True", "S5_PSEUDO_PASS=True EXIT=0 MAIN_UIA=18 MAIN_PSEUDO=18 PIC_SOUND_UIA=22 PIC_SOUND_PSEUDO=22 SHORTCUTS_PSEUDO=40 CLIPPED=0 OVERLAPPED=0\nALL_UIA_CHECKS_PASSED=True"));
				var outFileAnnounce = Path.Combine(tempDir, "notes-announce.md");
				var psiAnnounce = new ProcessStartInfo
				{
					FileName = "powershell",
					UseShellExecute = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					CreateNoWindow = true
				};
				psiAnnounce.ArgumentList.Add("-NoProfile");
				psiAnnounce.ArgumentList.Add("-ExecutionPolicy");
				psiAnnounce.ArgumentList.Add("Bypass");
				psiAnnounce.ArgumentList.Add("-File");
				psiAnnounce.ArgumentList.Add(scriptPath);
				psiAnnounce.ArgumentList.Add("-Version");
				psiAnnounce.ArgumentList.Add("1.9.1");
				psiAnnounce.ArgumentList.Add("-ChangelogPath");
				psiAnnounce.ArgumentList.Add(sampleChangelog);
				psiAnnounce.ArgumentList.Add("-CiRunUrl");
				psiAnnounce.ArgumentList.Add("https://github.com/mkduncan/Media-Player/actions/runs/11111111111");
				psiAnnounce.ArgumentList.Add("-MainCiRunUrl");
				psiAnnounce.ArgumentList.Add("https://github.com/mkduncan/Media-Player/actions/runs/22222222222");
				psiAnnounce.ArgumentList.Add("-UiaVerifiedInRelease");
				psiAnnounce.ArgumentList.Add("-UiaLogPath");
				psiAnnounce.ArgumentList.Add(sampleUiaLog);
				psiAnnounce.ArgumentList.Add("-OutFile");
				psiAnnounce.ArgumentList.Add(outFileAnnounce);

				using var procAnnounce = Process.Start(psiAnnounce)!;
				var stdoutAnnounce = procAnnounce.StandardOutput.ReadToEnd();
				var stderrAnnounce = procAnnounce.StandardError.ReadToEnd();
				Assert.True(procAnnounce.WaitForExit(30_000), "Get-ReleaseNotes.ps1 (announce) timed out.");
				Assert.True(procAnnounce.ExitCode == 0, $"Get-ReleaseNotes.ps1 (announce) failed ({procAnnounce.ExitCode}): {stderrAnnounce} {stdoutAnnounce}");
				var notesAnnounce = File.ReadAllText(outFileAnnounce);
				Assert.Contains("keyboard column reorder & restart persistence", notesAnnounce);
				Assert.Contains("`Volume` slider UIA `Volume 45%` / `Muted` help text", notesAnnounce);
				Assert.Contains("bookmarks workflow (`Ctrl+D`, `Bookmarks` submenu, `Shift+F2`/`F2` navigation with `Seek` slider UIA bookmark description and UIA bookmark announcements, `Ctrl+Shift+B`, plus seek-bar bookmark ticks visibility toggle across restart and live non-hover contrast (5.42:1)) verified", notesAnnounce);
				Assert.Contains("5 sessions:", notesAnnounce);
				Assert.Contains("pseudo-locale session against the separate test-only `-p:PseudoLocale=true` build (`qps-ploc`, 18/18 main-window controls, 22/22 `Picture & Sound` controls, and 40 shortcut descriptions pseudo-localized, 0 clipped, 0 overlapped)", notesAnnounce);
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
				var baseZip = Path.Combine(tempDir, "base.zip");
				System.IO.Compression.ZipFile.CreateFromDirectory(srcDir, baseZip);
				var originalZipBytes = File.ReadAllBytes(baseZip);
				var validHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(originalZipBytes)).ToLowerInvariant();
				var utf8 = new System.Text.UTF8Encoding(false);

				(string Zip, string Sums) PrepareCase(string name, byte[]? zipBytes, string sumsContent)
				{
					var caseDir = Path.Combine(tempDir, name);
					Directory.CreateDirectory(caseDir);
					var z = Path.Combine(caseDir, "MediaPlayer-test-win-x64.zip");
					if (zipBytes != null) File.WriteAllBytes(z, zipBytes);
					var s = Path.Combine(caseDir, "SHA256SUMS.txt");
					File.WriteAllText(s, sumsContent, utf8);
					return (z, s);
				}

				var corruptBytes = (byte[])originalZipBytes.Clone();
				corruptBytes[^1] ^= 0xFF;

				var validCase = PrepareCase("valid", originalZipBytes, $"{validHash}  MediaPlayer-test-win-x64.zip\n");
				var corruptCase = PrepareCase("corrupt", corruptBytes, $"{validHash}  MediaPlayer-test-win-x64.zip\n");
				var wrongNameCase = PrepareCase("wrongname", originalZipBytes, $"{validHash}  WrongName.zip\n");
				var malformedCase = PrepareCase("malformed", originalZipBytes, "not-a-sha256-line\n");
				var missingCase = PrepareCase("missing", null, $"{validHash}  MediaPlayer-test-win-x64.zip\n");

				var results = RunPowerShellBatch(tempDir, new List<(string Id, string ScriptPath, System.Collections.Generic.Dictionary<string, object> Params)>
				{
					("valid", scriptPath, new() { ["ZipPath"] = validCase.Zip, ["ChecksumsPath"] = validCase.Sums }),
					("corrupt", scriptPath, new() { ["ZipPath"] = corruptCase.Zip, ["ChecksumsPath"] = corruptCase.Sums }),
					("wrongname", scriptPath, new() { ["ZipPath"] = wrongNameCase.Zip, ["ChecksumsPath"] = wrongNameCase.Sums }),
					("malformed", scriptPath, new() { ["ZipPath"] = malformedCase.Zip, ["ChecksumsPath"] = malformedCase.Sums }),
					("missing", scriptPath, new() { ["ZipPath"] = missingCase.Zip, ["ChecksumsPath"] = missingCase.Sums })
				});

				Assert.Equal(5, results.Count);
				Assert.True(results["valid"].Passed, $"Expected valid zip to pass: {results["valid"].Output}");
				Assert.Contains("ZIP_CHECKSUM_VERIFIED=True", results["valid"].Output, StringComparison.Ordinal);
				Assert.False(results["corrupt"].Passed, $"Expected corrupted zip to fail: {results["corrupt"].Output}");
				Assert.Contains("mismatch", results["corrupt"].Output, StringComparison.OrdinalIgnoreCase);
				Assert.False(results["wrongname"].Passed, $"Expected wrong filename to fail: {results["wrongname"].Output}");
				Assert.False(results["malformed"].Passed, $"Expected malformed checksums to fail: {results["malformed"].Output}");
				Assert.False(results["missing"].Passed, $"Expected missing zip to fail: {results["missing"].Output}");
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
				var cleanJson = Path.Combine(tempDir, "clean.json");
				File.WriteAllText(cleanJson, "[{\"tag_name\":\"v1.0.0\",\"published_at\":\"2026-12-01T00:00:00Z\",\"draft\":false,\"body\":\"Clean release one.\\n\"},{\"tag_name\":\"v1.1.0\",\"published_at\":\"2026-12-02T00:00:00Z\",\"draft\":false,\"body\":\"Clean release two \\u2014 verified.\\n\"},{\"tag_name\":\"v1.2.0-draft\",\"published_at\":\"2026-12-03T00:00:00Z\",\"draft\":true,\"body\":\"Draft with \\u000B ctrl char ignored.\\n\"}]", utf8);

				var vtabJson = Path.Combine(tempDir, "vtab.json");
				File.WriteAllText(vtabJson, "[{\"tag_name\":\"v1.0.0\",\"published_at\":\"2026-12-01T00:00:00Z\",\"draft\":false,\"body\":\"Bad \\u000B1.7.0 notes.\\n\"}]", utf8);

				var caretJson = Path.Combine(tempDir, "caret.json");
				File.WriteAllText(caretJson, "[{\"tag_name\":\"v1.0.0\",\"published_at\":\"2026-12-01T00:00:00Z\",\"draft\":false,\"body\":\"Bad ^@7d39ac ref.\\n\"}]", utf8);

				var emptyJson = Path.Combine(tempDir, "empty.json");
				File.WriteAllText(emptyJson, "[]", utf8);

				var results = RunPowerShellBatch(tempDir, new List<(string Id, string ScriptPath, System.Collections.Generic.Dictionary<string, object> Params)>
				{
					("clean", scriptPath, new() { ["ReleasesJsonPath"] = cleanJson, ["MinExpectedCount"] = 2, ["RequireTag"] = "v1.1.0" }),
					("missing_tag", scriptPath, new() { ["ReleasesJsonPath"] = cleanJson, ["MinExpectedCount"] = 2, ["RequireTag"] = "v9.9.9" }),
					("vtab", scriptPath, new() { ["ReleasesJsonPath"] = vtabJson, ["MinExpectedCount"] = 1 }),
					("caret", scriptPath, new() { ["ReleasesJsonPath"] = caretJson, ["MinExpectedCount"] = 1 }),
					("empty", scriptPath, new() { ["ReleasesJsonPath"] = emptyJson, ["MinExpectedCount"] = 1 })
				});

				Assert.Equal(5, results.Count);
				Assert.True(results["clean"].Passed, $"Expected clean published set to pass: {results["clean"].Output}");
				Assert.Contains("ALL_PUBLISHED_RELEASE_NOTES_OK=True checked=2 failed=0", results["clean"].Output, StringComparison.Ordinal);
				Assert.False(results["missing_tag"].Passed, $"Expected missing RequireTag to fail: {results["missing_tag"].Output}");
				Assert.Contains("v9.9.9", results["missing_tag"].Output, StringComparison.Ordinal);
				Assert.False(results["vtab"].Passed, $"Expected vtab release to fail: {results["vtab"].Output}");
				Assert.False(results["caret"].Passed, $"Expected caret release to fail: {results["caret"].Output}");
				Assert.False(results["empty"].Passed, $"Expected empty release set to fail: {results["empty"].Output}");
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		private static System.Collections.Generic.Dictionary<string, (bool Passed, string Output)> RunPowerShellBatch(
			string tempDir,
			System.Collections.Generic.IReadOnlyList<(string Id, string ScriptPath, System.Collections.Generic.Dictionary<string, object> Params)> cases)
		{
			var utf8NoBom = new System.Text.UTF8Encoding(false);
			var inputPath = Path.Combine(tempDir, $"ps_batch_in_{Guid.NewGuid():N}.json");
			var outputPath = Path.Combine(tempDir, $"ps_batch_out_{Guid.NewGuid():N}.json");
			var harnessPath = Path.Combine(tempDir, $"ps_batch_{Guid.NewGuid():N}.ps1");

			var payload = new System.Collections.Generic.List<object>(cases.Count);
			foreach (var c in cases)
			{
				payload.Add(new { id = c.Id, script = c.ScriptPath, parameters = c.Params });
			}
			File.WriteAllText(inputPath, System.Text.Json.JsonSerializer.Serialize(payload), utf8NoBom);

			File.WriteAllText(harnessPath, @"param([string]$InputPath, [string]$OutputPath)
$ErrorActionPreference = 'Stop'
$cases = Get-Content -LiteralPath $InputPath -Raw -Encoding UTF8 | ConvertFrom-Json
$results = @()
foreach ($c in @($cases)) {
    $splat = @{}
    if ($null -ne $c.parameters) {
        foreach ($prop in $c.parameters.PSObject.Properties) {
            $splat[$prop.Name] = $prop.Value
        }
    }
    $passed = $false
    $output = ''
    try {
        $captured = & ([string]$c.script) @splat 6>&1 2>&1
        $output = ($captured | Out-String).Trim()
        $passed = $true
    }
    catch {
        $output = $_.Exception.Message
        $passed = $false
    }
    $results += [pscustomobject]@{
        id = [string]$c.id
        passed = [bool]$passed
        output = [string]$output
    }
}
$utf8NoBom = New-Object System.Text.UTF8Encoding ($false)
[System.IO.File]::WriteAllText($OutputPath, ($results | ConvertTo-Json -Depth 4 -Compress), $utf8NoBom)
", utf8NoBom);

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
			psi.ArgumentList.Add(harnessPath);
			psi.ArgumentList.Add("-InputPath");
			psi.ArgumentList.Add(inputPath);
			psi.ArgumentList.Add("-OutputPath");
			psi.ArgumentList.Add(outputPath);

			using var proc = Process.Start(psi)!;
			var stdout = proc.StandardOutput.ReadToEnd();
			var stderr = proc.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(60_000), "PowerShell batch harness timed out.");
			Assert.True(proc.ExitCode == 0, $"PowerShell batch harness failed ({proc.ExitCode}): {stderr} {stdout}");

			var map = new System.Collections.Generic.Dictionary<string, (bool Passed, string Output)>(StringComparer.Ordinal);
			using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(outputPath, utf8NoBom));
			var root = doc.RootElement;
			var items = root.ValueKind == System.Text.Json.JsonValueKind.Array ? root.EnumerateArray() : new[] { root }.AsEnumerable();
			foreach (var item in items)
			{
				map[item.GetProperty("id").GetString()!] = (
					item.GetProperty("passed").GetBoolean(),
					item.GetProperty("output").GetString() ?? string.Empty);
			}
			return map;
		}

		[Fact]
		public void CurrentVersionChangelogSection_IsCleanAndHasNoBareWorkflowRunIds()
		{
			var runUrlRegex = new System.Text.RegularExpressions.Regex(@"/actions/runs/\d{8,14}\b");
			var bareRunRegex = new System.Text.RegularExpressions.Regex(@"(?i)\b(?:run|runs|CI|CodeQL|Mutation|Release)\s+`?\d{9,14}`?\b");

			// Self-check: ensure the guard matches the exact patterns that Test-ReleaseNotesText.ps1 enforces.
			Assert.Matches(runUrlRegex, "https://github.com/mkduncan/Media-Player/actions/runs/50468514643");
			Assert.Matches(bareRunRegex, "PR #54 (run `50468514643`)");

			var repoRoot = FindRepoRoot();
			var propsPath = Path.Combine(repoRoot, "Directory.Build.props");
			var propsDoc = System.Xml.Linq.XDocument.Load(propsPath);
			var version = propsDoc.Descendants("Version").FirstOrDefault()?.Value?.Trim();
			Assert.False(string.IsNullOrWhiteSpace(version), "Could not read <Version> from Directory.Build.props.");

			var changelogPath = Path.Combine(repoRoot, "CHANGELOG.md");
			var lines = File.ReadAllLines(changelogPath, System.Text.Encoding.UTF8);
			var escapedVersion = System.Text.RegularExpressions.Regex.Escape(version!);
			var headingRegex = new System.Text.RegularExpressions.Regex($@"^##\s+\[?{escapedVersion}\]?(?:\s|$)");
			var headingIndex = Array.FindIndex(lines, line => headingRegex.IsMatch(line));
			Assert.True(headingIndex >= 0, $"Section for version '{version}' not found in CHANGELOG.md.");

			var heading = lines[headingIndex];
			Assert.Matches(new System.Text.RegularExpressions.Regex(@"^##\s+\[?" + escapedVersion + @"\]?\s+-\s+\d{4}-\d{2}-\d{2}\s*$"), heading);
			Assert.DoesNotContain("unpublished", heading, StringComparison.OrdinalIgnoreCase);

			var bodyLines = new System.Collections.Generic.List<string>();
			for (var i = headingIndex + 1; i < lines.Length; i++)
			{
				if (System.Text.RegularExpressions.Regex.IsMatch(lines[i], @"^##\s+") ||
					System.Text.RegularExpressions.Regex.IsMatch(lines[i], @"^\[[^\]]+\]:\s+https?://"))
				{
					break;
				}
				bodyLines.Add(lines[i]);
			}

			var body = string.Join("\n", bodyLines).Trim();
			Assert.False(string.IsNullOrWhiteSpace(body), $"Section for version '{version}' in CHANGELOG.md is empty.");

			for (var i = 0; i < body.Length; i++)
			{
				var code = (int)body[i];
				if (code is 0x0A or 0x0D) continue;
				Assert.False(code < 0x20 || (code >= 0x7F && code <= 0x9F),
					$"Control character U+{code:X4} found in CHANGELOG.md [{version}] at offset {i}.");
				Assert.False(code == 0xFFFD,
					$"Unicode replacement character U+FFFD found in CHANGELOG.md [{version}] at offset {i}.");
			}

			Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"\^(?:@|\[)"), body);
			Assert.False(runUrlRegex.IsMatch(body),
				$"CHANGELOG.md [{version}] contains a workflow run URL; link docs/VERIFICATION.md instead so failing runs cannot block release.yml.");
			Assert.False(bareRunRegex.IsMatch(body),
				$"CHANGELOG.md [{version}] contains a bare workflow run ID; link docs/VERIFICATION.md instead so failing runs cannot block release.yml.");
		}

		[Fact]
		public void ReleaseWorkflow_VerifiesDraftUploadBeforePublishing_AndHasNoCircularLocalChecksumCheck()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Invoke-DraftReleaseVerifyAndPublish.ps1");
			var workflowPath = Path.Combine(repoRoot, ".github", "workflows", "release.yml");
			Assert.True(File.Exists(scriptPath), $"Script not found at {scriptPath}");
			Assert.True(File.Exists(workflowPath), $"Workflow not found at {workflowPath}");

			var tempDir = Path.Combine(Path.GetTempPath(), $"DraftReleaseGuardTest_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var dummyNotes = Path.Combine(tempDir, "notes.md");
				var dummyZip = Path.Combine(tempDir, "dummy.zip");
				var dummySums = Path.Combine(tempDir, "SHA256SUMS.txt");
				File.WriteAllText(dummyNotes, "Test notes\n");
				File.WriteAllBytes(dummyZip, new byte[] { 1, 2, 3, 4 });
				File.WriteAllText(dummySums, "0000000000000000000000000000000000000000000000000000000000000000  dummy.zip\n");

				var results = RunPowerShellBatch(tempDir, new List<(string Id, string ScriptPath, System.Collections.Generic.Dictionary<string, object> Params)>
				{
					("corrupt_without_dryrun", scriptPath, new()
					{
						["Repository"] = "mkduncan/Media-Player",
						["TagName"] = "v0.0.0-test",
						["TargetCommitish"] = "0000000",
						["Title"] = "Test",
						["NotesFile"] = dummyNotes,
						["ZipPath"] = dummyZip,
						["ChecksumsPath"] = dummySums,
						["CorruptUpload"] = true
					}),
					("missing_zip", scriptPath, new()
					{
						["Repository"] = "mkduncan/Media-Player",
						["TagName"] = "v0.0.0-test",
						["TargetCommitish"] = "0000000",
						["Title"] = "Test",
						["NotesFile"] = dummyNotes,
						["ZipPath"] = Path.Combine(tempDir, "missing.zip"),
						["ChecksumsPath"] = dummySums,
						["DryRun"] = true
					}),
					("missing_notes", scriptPath, new()
					{
						["Repository"] = "mkduncan/Media-Player",
						["TagName"] = "v0.0.0-test",
						["TargetCommitish"] = "0000000",
						["Title"] = "Test",
						["NotesFile"] = Path.Combine(tempDir, "missing.md"),
						["ZipPath"] = dummyZip,
						["ChecksumsPath"] = dummySums,
						["DryRun"] = true
					})
				});

				Assert.False(results["corrupt_without_dryrun"].Passed);
				Assert.Contains("-CorruptUpload is only allowed with -DryRun", results["corrupt_without_dryrun"].Output);
				Assert.False(results["missing_zip"].Passed);
				Assert.Contains("Release archive not found", results["missing_zip"].Output);
				Assert.False(results["missing_notes"].Passed);
				Assert.Contains("Release notes file not found", results["missing_notes"].Output);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}

			var yaml = File.ReadAllText(workflowPath, System.Text.Encoding.UTF8);
			Assert.DoesNotContain("gh release create", yaml, StringComparison.Ordinal);
			Assert.DoesNotContain("payload.txt", yaml, StringComparison.Ordinal);
			Assert.DoesNotContain("Media Player dry-run release notes", yaml, StringComparison.Ordinal);

			var packageMarker = "- name: Package and smoke-test extracted release zip";
			var uiaMarker = "- name: Clean-profile UI Automation check (extracted release zip)";
			var attestMarker = "- name: Attest build provenance";
			var notesMarker = "- name: Generate and validate final release notes";
			var publishMarker = "- name: Create draft release, verify downloaded zip, and publish";
			var cleanupMarker = "- name: Verify no dry-run draft remains (dry run)";
			var postPublishMarker = "- name: Verify every published release body (post-publish)";

			var packageIdx = yaml.IndexOf(packageMarker, StringComparison.Ordinal);
			var uiaIdx = yaml.IndexOf(uiaMarker, StringComparison.Ordinal);
			var attestIdx = yaml.IndexOf(attestMarker, StringComparison.Ordinal);
			var notesIdx = yaml.IndexOf(notesMarker, StringComparison.Ordinal);
			var publishIdx = yaml.IndexOf(publishMarker, StringComparison.Ordinal);
			var cleanupIdx = yaml.IndexOf(cleanupMarker, StringComparison.Ordinal);
			var postPublishIdx = yaml.IndexOf(postPublishMarker, StringComparison.Ordinal);

			Assert.True(packageIdx >= 0 && uiaIdx > packageIdx, "Could not locate Package and smoke-test step bounds in release.yml.");
			Assert.True(attestIdx > uiaIdx && notesIdx > attestIdx, "Could not locate Attest build provenance step bounds in release.yml.");
			Assert.True(publishIdx > notesIdx, "Missing draft release verify/publish step in release.yml.");
			Assert.True(cleanupIdx > publishIdx, "Missing dry-run draft cleanup verification step in release.yml.");
			Assert.True(postPublishIdx > cleanupIdx, "Missing post-publish all-releases notes validation step in release.yml.");

			var packageSection = yaml.Substring(packageIdx, uiaIdx - packageIdx);
			var uiaSection = yaml.Substring(uiaIdx, attestIdx - uiaIdx);
			var attestSection = yaml.Substring(attestIdx, notesIdx - attestIdx);
			var notesSection = yaml.Substring(notesIdx, publishIdx - notesIdx);
			var publishSection = yaml.Substring(publishIdx, cleanupIdx - publishIdx);
			var cleanupSection = yaml.Substring(cleanupIdx, postPublishIdx - cleanupIdx);
			var postPublishSection = yaml.Substring(postPublishIdx);

			const string fullRunCondition = "if: github.event_name == 'push' || inputs.dry_run_check_all_releases != true";
			Assert.Contains(fullRunCondition, packageSection, StringComparison.Ordinal);
			Assert.DoesNotContain("Test-ReleaseZipChecksum.ps1", packageSection, StringComparison.Ordinal);
			Assert.Contains(fullRunCondition, uiaSection, StringComparison.Ordinal);
			Assert.Contains("if: github.event_name == 'push'", attestSection, StringComparison.Ordinal);
			Assert.DoesNotContain("inputs.dry_run_check_all_releases", attestSection, StringComparison.Ordinal);
			Assert.Contains(fullRunCondition, notesSection, StringComparison.Ordinal);
			Assert.Contains("tools/Get-ReleaseNotes.ps1", notesSection, StringComparison.Ordinal);
			Assert.DoesNotContain("-CiRunUrl", notesSection, StringComparison.Ordinal);
			Assert.Contains("tools/Get-ReleaseComparison.ps1", notesSection, StringComparison.Ordinal);
			Assert.Contains("tools/Select-ReleasedMutationRuns.ps1", notesSection, StringComparison.Ordinal);
			Assert.Contains("-ReleasedShasCsv", notesSection, StringComparison.Ordinal);
			Assert.Contains("-ExcludeCommitSha $targetSha", notesSection, StringComparison.Ordinal);
			Assert.Contains("head_sha -ne $targetSha", notesSection, StringComparison.Ordinal);
			Assert.DoesNotContain("[int64]$_.id -le [int64]$mutRun.id", notesSection, StringComparison.Ordinal);
			// Push-branch tag UTC date check must read the tag/commit date instead of runner wall clock.
			var versionStepIdx = yaml.IndexOf("- name: Verify version, tag match, and changelog UTC date", StringComparison.Ordinal);
			Assert.True(versionStepIdx >= 0);
			var versionStepEnd = yaml.IndexOf("- uses: actions/setup-dotnet", versionStepIdx, StringComparison.Ordinal);
			var versionStep = yaml.Substring(versionStepIdx, versionStepEnd - versionStepIdx);
			var pushBranchIdx = versionStep.IndexOf("if ('${{ github.event_name }}' -eq 'push')", StringComparison.Ordinal);
			var elseBranchIdx = versionStep.IndexOf("} else {", pushBranchIdx, StringComparison.Ordinal);
			Assert.True(pushBranchIdx >= 0 && elseBranchIdx > pushBranchIdx);
			var pushDateBranch = versionStep.Substring(pushBranchIdx, elseBranchIdx - pushBranchIdx);
			Assert.Contains("git/ref/tags/", pushDateBranch, StringComparison.Ordinal);
			Assert.Contains("tagger.date", pushDateBranch, StringComparison.Ordinal);
			Assert.DoesNotContain("Get-Date", pushDateBranch, StringComparison.Ordinal);
			Assert.Contains("-ComparisonMarkdownPath", notesSection, StringComparison.Ordinal);
			Assert.Contains("RELEASE_NOTES_SHA256=", notesSection, StringComparison.Ordinal);
			Assert.Contains("tools/Test-ReleaseNotesText.ps1", notesSection, StringComparison.Ordinal);
			Assert.Contains("-CheckCitedRuns", notesSection, StringComparison.Ordinal);
			Assert.Contains("tools/Test-ReleaseRegressionsInNotes.ps1", notesSection, StringComparison.Ordinal);
			Assert.Contains("dry_run_strip_regression_line", notesSection, StringComparison.Ordinal);
			var dispatchBlockIdx = notesSection.IndexOf("github.event_name", StringComparison.Ordinal);
			var stripIdx = notesSection.IndexOf("dry_run_strip_regression_line", StringComparison.Ordinal);
			Assert.True(dispatchBlockIdx >= 0 && stripIdx > dispatchBlockIdx, "dry_run_strip_regression_line must only run inside workflow_dispatch.");
			Assert.Contains(fullRunCondition, publishSection, StringComparison.Ordinal);
			Assert.Contains("tools/Invoke-DraftReleaseVerifyAndPublish.ps1", publishSection, StringComparison.Ordinal);
			Assert.Contains("-DryRun", publishSection, StringComparison.Ordinal);
			Assert.Contains("if: always()", cleanupSection, StringComparison.Ordinal);
			Assert.Contains("DRY_RUN_DRAFT_CLEANUP_VERIFIED=True", cleanupSection, StringComparison.Ordinal);
			Assert.Contains("github.event_name == 'push'", postPublishSection, StringComparison.Ordinal);
			Assert.Contains("tools/Test-AllPublishedReleaseNotes.ps1", postPublishSection, StringComparison.Ordinal);
			Assert.Contains("-RequireTag", postPublishSection, StringComparison.Ordinal);
			Assert.DoesNotMatch(new System.Text.RegularExpressions.Regex(@"-MinExpectedCount\s+\d+"), yaml);
			Assert.Contains("-MinExpectedCount $expectedCount", yaml, StringComparison.Ordinal);

			var postDigestMarker = "- name: Verify published release zip digest (post-publish)";
			var postDigestIdx = yaml.IndexOf(postDigestMarker, StringComparison.Ordinal);
			Assert.True(postDigestIdx > publishIdx && postDigestIdx < postPublishIdx, "Post-publish digest check must run strictly after publish and before all-releases notes check.");
			var postDigestSection = yaml.Substring(postDigestIdx, postPublishIdx - postDigestIdx);
			Assert.Contains("if: github.event_name == 'push'", postDigestSection, StringComparison.Ordinal);
			Assert.Contains("tools/Test-PublishedReleaseDigest.ps1", postDigestSection, StringComparison.Ordinal);

			var invokeScript = File.ReadAllText(scriptPath, System.Text.Encoding.UTF8);
			Assert.Contains("DRAFT_NOTES_BYTE_IDENTICAL=True", invokeScript, StringComparison.Ordinal);
			Assert.Contains("DRAFT_DRY_RUN_DELETED=True", invokeScript, StringComparison.Ordinal);
			Assert.Single(Regex.Matches(invokeScript, Regex.Escape("$releaseId = [int64]0")).Cast<Match>());
			var finallyIdx = invokeScript.IndexOf("finally", StringComparison.Ordinal);
			Assert.True(finallyIdx >= 0, "Invoke-DraftReleaseVerifyAndPublish.ps1 must have a finally block.");
			Assert.Contains("-X DELETE", invokeScript.Substring(finallyIdx), StringComparison.Ordinal);
		}

		[Fact]
		public void GetReleaseNotesScript_ValidatesExpectedUtcDateAndProducesDeterministicNotesWithoutRunId()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Get-ReleaseNotes.ps1");
			var tempDir = Path.Combine(Path.GetTempPath(), $"ReleaseNotesDeterministicTest_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var datedChangelog = Path.Combine(tempDir, "CHANGELOG-dated.md");
				var undatedChangelog = Path.Combine(tempDir, "CHANGELOG-undated.md");
				var out1 = Path.Combine(tempDir, "notes1.md");
				var out2 = Path.Combine(tempDir, "notes2.md");
				var outMismatch = Path.Combine(tempDir, "notes-mismatch.md");
				var outUndated = Path.Combine(tempDir, "notes-undated.md");
				const string mainUrl = "https://github.com/mkduncan/Media-Player/actions/runs/50651576992";
				const string commitSha = "f4ba56753e72bd6596bae034ed1859f294acd51e";

				File.WriteAllText(datedChangelog, "## [1.12.1] - 2026-12-20\n\n### Fixed\n- Deterministic release notes.\n");
				File.WriteAllText(undatedChangelog, "## [1.12.1]\n\n### Fixed\n- Missing date.\n");

				var baseParams = new System.Collections.Generic.Dictionary<string, object>
				{
					["Version"] = "1.12.1",
					["ChangelogPath"] = datedChangelog,
					["ExpectedUtcDate"] = "2026-12-20",
					["TargetCommitSha"] = commitSha,
					["MainCiRunUrl"] = mainUrl,
					["TestSummary"] = "656/656 passed (0 skipped)",
					["CoverageSummary"] = "Coverage summary (solution): Lines 81.00% (17377/21453), Branches 68.50% (7229/10552)",
					["MutationSummary"] = "Mutation testing (report-only, 12 files): 94.25% killed (2181/2314, 25 timeouts)"
				};

				var p1 = new System.Collections.Generic.Dictionary<string, object>(baseParams) { ["OutFile"] = out1 };
				var p2 = new System.Collections.Generic.Dictionary<string, object>(baseParams) { ["OutFile"] = out2 };
				var pMismatch = new System.Collections.Generic.Dictionary<string, object>(baseParams)
				{
					["ExpectedUtcDate"] = "2026-12-21",
					["OutFile"] = outMismatch
				};
				var pUndated = new System.Collections.Generic.Dictionary<string, object>(baseParams)
				{
					["ChangelogPath"] = undatedChangelog,
					["OutFile"] = outUndated
				};

				var results = RunPowerShellBatch(tempDir, new List<(string Id, string ScriptPath, System.Collections.Generic.Dictionary<string, object> Params)>
				{
					("run1", scriptPath, p1),
					("run2", scriptPath, p2),
					("mismatch", scriptPath, pMismatch),
					("undated", scriptPath, pUndated)
				});

				Assert.True(results["run1"].Passed, $"Expected run1 to pass: {results["run1"].Output}");
				Assert.True(results["run2"].Passed, $"Expected run2 to pass: {results["run2"].Output}");
				var bytes1 = File.ReadAllBytes(out1);
				var bytes2 = File.ReadAllBytes(out2);
				Assert.Equal(bytes1, bytes2);

				var text = File.ReadAllText(out1);
				Assert.Contains("### Build and Verification", text, StringComparison.Ordinal);
				Assert.Contains($"- **Verified commit:** `{commitSha}`", text, StringComparison.Ordinal);
				Assert.Contains($"- **Verified `main` CI run on tagged commit:** {mainUrl}", text, StringComparison.Ordinal);
				Assert.DoesNotContain("Release workflow run", text, StringComparison.Ordinal);

				Assert.False(results["mismatch"].Passed, "Expected mismatched ExpectedUtcDate to fail.");
				Assert.Contains("does not match expected UTC date", results["mismatch"].Output, StringComparison.Ordinal);

				Assert.False(results["undated"].Passed, "Expected undated changelog section to fail.");
				Assert.Contains("missing a YYYY-MM-DD UTC date", results["undated"].Output, StringComparison.Ordinal);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void GetReleaseComparisonAndRegressionsGate_GeneratesComparisonAndFailsWhenAnyRegressionIsMissing()
		{
			var repoRoot = FindRepoRoot();
			var cmpScript = Path.Combine(repoRoot, "tools", "Get-ReleaseComparison.ps1");
			var notesScript = Path.Combine(repoRoot, "tools", "Get-ReleaseNotes.ps1");
			var gateScript = Path.Combine(repoRoot, "tools", "Test-ReleaseRegressionsInNotes.ps1");
			var tempDir = Path.Combine(Path.GetTempPath(), $"ReleaseComparisonTest_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var prevJsonPath = Path.Combine(tempDir, "prev-release.json");
				var changelogPath = Path.Combine(tempDir, "CHANGELOG.md");
				File.WriteAllText(changelogPath, "## [1.12.1] - 2026-12-21\n\n### Fixed\n- Regression comparison check.\n");
				File.WriteAllText(prevJsonPath, """
				[
				  {
				    "tag_name": "dry-run-99999",
				    "draft": true,
				    "prerelease": false,
				    "published_at": "2026-12-20T19:00:00Z",
				    "body": "placeholder",
				    "assets": []
				  },
				  {
				    "tag_name": "v1.12.0",
				    "draft": false,
				    "prerelease": false,
				    "published_at": "2026-12-20T18:09:07Z",
				    "body": "### Build and Verification\n  - Full unfiltered xUnit suite (`656/656 passed (0 skipped)`) with Coverlet Cobertura coverage report\n  - Coverage summary (solution): Lines 81.01% (17381/21453), Branches 68.52% (7231/10552)\n  - Mutation testing (report-only, 12 files): 94.25% killed (2181/2314, 25 timeouts; 95.33% detected, 2206/2314)\n",
				    "assets": [
				      { "name": "MediaPlayer-1.12.0-win-x64.zip", "size": 204560231 }
				    ]
				  }
				]
				""");

				// Case 1: all 5 metrics regress
				var regMd = Path.Combine(tempDir, "reg.md");
				var regJson = Path.Combine(tempDir, "reg.json");
				var regNotes = Path.Combine(tempDir, "reg-notes.md");

				// Case 2: all 5 metrics improve / tie
				var okMd = Path.Combine(tempDir, "ok.md");
				var okJson = Path.Combine(tempDir, "ok.json");
				var okNotes = Path.Combine(tempDir, "ok-notes.md");

				var step1 = RunPowerShellBatch(tempDir, new List<(string Id, string ScriptPath, System.Collections.Generic.Dictionary<string, object> Params)>
				{
					("cmp_reg", cmpScript, new System.Collections.Generic.Dictionary<string, object>
					{
						["PreviousReleaseJsonPath"] = prevJsonPath,
						["TestSummary"] = "650/650 passed (0 skipped)",
						["CoverageSummary"] = "Coverage summary (solution): Lines 80.99% (17375/21453), Branches 68.50% (7229/10552)",
						["MutationSummary"] = "Mutation testing (report-only, 12 files): 94.00% killed (2175/2314, 25 timeouts; 95.08% detected, 2200/2314)",
						["ZipBytes"] = 204560770L,
						["OutMarkdownPath"] = regMd,
						["OutJsonPath"] = regJson
					}),
					("cmp_ok", cmpScript, new System.Collections.Generic.Dictionary<string, object>
					{
						["PreviousReleaseJsonPath"] = prevJsonPath,
						["TestSummary"] = "660/660 passed (0 skipped)",
						["CoverageSummary"] = "Coverage summary (solution): Lines 81.20% (17420/21453), Branches 69.00% (7280/10552)",
						["MutationSummary"] = "Mutation testing (report-only, 12 files): 94.50% killed (2187/2314, 20 timeouts; 95.40% detected, 2207/2314)",
						["ZipBytes"] = 204560000L,
						["OutMarkdownPath"] = okMd,
						["OutJsonPath"] = okJson
					})
				});
				Assert.True(step1["cmp_reg"].Passed, $"cmp_reg failed: {step1["cmp_reg"].Output}");
				Assert.True(step1["cmp_ok"].Passed, $"cmp_ok failed: {step1["cmp_ok"].Output}");
				Assert.Contains("regressions=5", step1["cmp_reg"].Output, StringComparison.Ordinal);
				Assert.Contains("regressions=0", step1["cmp_ok"].Output, StringComparison.Ordinal);

				var step2 = RunPowerShellBatch(tempDir, new List<(string Id, string ScriptPath, System.Collections.Generic.Dictionary<string, object> Params)>
				{
					("notes_reg", notesScript, new System.Collections.Generic.Dictionary<string, object>
					{
						["Version"] = "1.12.1",
						["ChangelogPath"] = changelogPath,
						["ExpectedUtcDate"] = "2026-12-21",
						["TargetCommitSha"] = "0123456789abcdef0123456789abcdef01234567",
						["MainCiRunUrl"] = "https://github.com/mkduncan/Media-Player/actions/runs/50651576992",
						["TestSummary"] = "650/650 passed (0 skipped)",
						["CoverageSummary"] = "Coverage summary (solution): Lines 80.99% (17375/21453), Branches 68.50% (7229/10552)",
						["MutationSummary"] = "Mutation testing (report-only, 12 files): 94.00% killed (2175/2314, 25 timeouts; 95.08% detected, 2200/2314)",
						["ComparisonMarkdownPath"] = regMd,
						["OutFile"] = regNotes
					}),
					("notes_ok", notesScript, new System.Collections.Generic.Dictionary<string, object>
					{
						["Version"] = "1.12.1",
						["ChangelogPath"] = changelogPath,
						["ExpectedUtcDate"] = "2026-12-21",
						["TargetCommitSha"] = "0123456789abcdef0123456789abcdef01234567",
						["MainCiRunUrl"] = "https://github.com/mkduncan/Media-Player/actions/runs/50651576992",
						["TestSummary"] = "660/660 passed (0 skipped)",
						["CoverageSummary"] = "Coverage summary (solution): Lines 81.20% (17420/21453), Branches 69.00% (7280/10552)",
						["MutationSummary"] = "Mutation testing (report-only, 12 files): 94.50% killed (2187/2314, 20 timeouts; 95.40% detected, 2207/2314)",
						["ComparisonMarkdownPath"] = okMd,
						["OutFile"] = okNotes
					})
				});
				Assert.True(step2["notes_reg"].Passed, $"notes_reg failed: {step2["notes_reg"].Output}");
				Assert.True(step2["notes_ok"].Passed, $"notes_ok failed: {step2["notes_ok"].Output}");
				Assert.Contains("No measured regressions against `v1.12.0`.", File.ReadAllText(okNotes), StringComparison.Ordinal);

				var regNotesText = File.ReadAllText(regNotes);
				var batch = new List<(string Id, string ScriptPath, System.Collections.Generic.Dictionary<string, object> Params)>
				{
					("gate_reg_pass", gateScript, new System.Collections.Generic.Dictionary<string, object> { ["NotesPath"] = regNotes, ["ComparisonJsonPath"] = regJson }),
					("gate_ok_pass", gateScript, new System.Collections.Generic.Dictionary<string, object> { ["NotesPath"] = okNotes, ["ComparisonJsonPath"] = okJson })
				};
				var keys = new[] { ("tests", "**Tests:**"), ("line_coverage", "**Line coverage:**"), ("branch_coverage", "**Branch coverage:**"), ("mutation_killed", "**Mutation score (killed):**"), ("zip_size", "**Zip size (`win-x64`):**") };
				foreach (var (key, marker) in keys)
				{
					var strippedPath = Path.Combine(tempDir, $"stripped-{key}.md");
					var kept = System.Linq.Enumerable.Where(regNotesText.Replace("\r\n", "\n").Split('\n'), l => !l.Contains(marker, StringComparison.Ordinal));
					File.WriteAllText(strippedPath, string.Join("\n", kept));
					batch.Add(($"strip_{key}", gateScript, new System.Collections.Generic.Dictionary<string, object> { ["NotesPath"] = strippedPath, ["ComparisonJsonPath"] = regJson }));
				}

				var step3 = RunPowerShellBatch(tempDir, batch);
				Assert.True(step3["gate_reg_pass"].Passed, $"gate_reg_pass failed: {step3["gate_reg_pass"].Output}");
				Assert.Contains("RELEASE_REGRESSIONS_VERIFIED=True previous=v1.12.0 regressions=5", step3["gate_reg_pass"].Output, StringComparison.Ordinal);
				Assert.True(step3["gate_ok_pass"].Passed, $"gate_ok_pass failed: {step3["gate_ok_pass"].Output}");
				Assert.Contains("RELEASE_REGRESSIONS_VERIFIED=True previous=v1.12.0 regressions=0", step3["gate_ok_pass"].Output, StringComparison.Ordinal);
				foreach (var (key, _) in keys)
				{
					Assert.False(step3[$"strip_{key}"].Passed, $"Expected stripping '{key}' regression line to fail gate.");
					Assert.Contains($"'{key}'", step3[$"strip_{key}"].Output, StringComparison.Ordinal);
				}

				// Case 3: like-with-like CI summaries + baseline mutation range classification
				var varMd = Path.Combine(tempDir, "var.md");
				var varJson = Path.Combine(tempDir, "var.json");
				var dropMd = Path.Combine(tempDir, "drop.md");
				var dropJson = Path.Combine(tempDir, "drop.json");
				var step4 = RunPowerShellBatch(tempDir, new List<(string Id, string ScriptPath, System.Collections.Generic.Dictionary<string, object> Params)>
				{
					("cmp_variation", cmpScript, new System.Collections.Generic.Dictionary<string, object>
					{
						["PreviousReleaseJsonPath"] = prevJsonPath,
						["PreviousTestSummary"] = "656/656 passed (0 skipped)",
						["PreviousCoverageSummary"] = "Coverage summary (solution): Lines 80.98% (17370/21453), Branches 68.50% (7229/10552)",
						["TestSummary"] = "665/665 passed (0 skipped)",
						["CoverageSummary"] = "Coverage summary (solution): Lines 80.98% (17370/21453), Branches 68.52% (7231/10552)",
						["MutationSummary"] = "Mutation testing (report-only, 12 files): 94.17% killed (2179/2314, 25 timeouts; 95.25% detected, 2204/2314)",
						["BaselineMutationKilledPcts"] = "94.25,94.17,94.25",
						["ZipBytes"] = 204560231L,
						["OutMarkdownPath"] = varMd,
						["OutJsonPath"] = varJson
					}),
					("cmp_real_drop", cmpScript, new System.Collections.Generic.Dictionary<string, object>
					{
						["PreviousReleaseJsonPath"] = prevJsonPath,
						["PreviousTestSummary"] = "656/656 passed (0 skipped)",
						["PreviousCoverageSummary"] = "Coverage summary (solution): Lines 80.98% (17370/21453), Branches 68.50% (7229/10552)",
						["TestSummary"] = "665/665 passed (0 skipped)",
						["CoverageSummary"] = "Coverage summary (solution): Lines 80.98% (17370/21453), Branches 68.52% (7231/10552)",
						["MutationSummary"] = "Mutation testing (report-only, 12 files): 93.50% killed (2164/2314, 25 timeouts; 94.50% detected, 2187/2314)",
						["BaselineMutationKilledPcts"] = "94.25,94.17,94.25",
						["ZipBytes"] = 204560231L,
						["OutMarkdownPath"] = dropMd,
						["OutJsonPath"] = dropJson
					})
				});
				Assert.True(step4["cmp_variation"].Passed, $"cmp_variation failed: {step4["cmp_variation"].Output}");
				Assert.Contains("regressions=0", step4["cmp_variation"].Output, StringComparison.Ordinal);
				var varText = File.ReadAllText(varMd);
				Assert.Contains("(CI vs CI):", varText, StringComparison.Ordinal);
				Assert.Contains("80.98%", varText, StringComparison.Ordinal);
				Assert.Contains("last 3 released baseline runs: 94.17%-94.25%", varText, StringComparison.Ordinal);
				Assert.Contains("run-to-run variation", varText, StringComparison.Ordinal);
				Assert.DoesNotContain(", regression)", varText, StringComparison.Ordinal);

				Assert.True(step4["cmp_real_drop"].Passed, $"cmp_real_drop failed: {step4["cmp_real_drop"].Output}");
				Assert.Contains("regressions=1", step4["cmp_real_drop"].Output, StringComparison.Ordinal);
				Assert.Contains("metrics=mutation_killed", step4["cmp_real_drop"].Output, StringComparison.Ordinal);
				var dropText = File.ReadAllText(dropMd);
				Assert.Contains("last 3 released baseline runs: 94.17%-94.25%", dropText, StringComparison.Ordinal);
				Assert.Contains(", regression)", dropText, StringComparison.Ordinal);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void SelectReleasedMutationRunsAndComparison_ExcludesUnreleasedMainRunsAndFlags90PctAsRegression()
		{
			var repoRoot = FindRepoRoot();
			var selectorScript = Path.Combine(repoRoot, "tools", "Select-ReleasedMutationRuns.ps1");
			var cmpScript = Path.Combine(repoRoot, "tools", "Get-ReleaseComparison.ps1");
			Assert.True(File.Exists(selectorScript), $"Missing {selectorScript}");

			var tempDir = Path.Combine(Path.GetTempPath(), $"ReleasedMutSelTest_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				const string shaV1130 = "7dec5c499b3112779716cdb72b7d8dd8293bb4cb";
				const string shaUnreleasedLow = "232d36d111111111111111111111111111111111";
				const string shaV1121 = "be67e2a222222222222222222222222222222222";
				const string shaV1120 = "f4ba56753e72bd6596bae034ed1859f294acd51e";
				const string shaCandidate = "57f9ca98cf83cc67257b205e4566e9745e2899bb";

				var runsPath = Path.Combine(tempDir, "main-runs.json");
				var selectedPath = Path.Combine(tempDir, "selected-runs.json");
				var prevRelPath = Path.Combine(tempDir, "prev-rel.json");
				var regMd = Path.Combine(tempDir, "reg90.md");
				var regJson = Path.Combine(tempDir, "reg90.json");
				var varMd = Path.Combine(tempDir, "var9430.md");
				var varJson = Path.Combine(tempDir, "var9430.json");

				File.WriteAllText(runsPath, $$"""
				{
				  "workflow_runs": [
				    { "id": 51999999999, "path": ".github/workflows/mutation.yml", "status": "completed", "conclusion": "success", "head_sha": "{{shaCandidate}}" },
				    { "id": 51072566529, "path": ".github/workflows/mutation.yml", "status": "completed", "conclusion": "success", "head_sha": "{{shaV1130}}" },
				    { "id": 50955348416, "path": ".github/workflows/mutation.yml", "status": "completed", "conclusion": "success", "head_sha": "{{shaUnreleasedLow}}" },
				    { "id": 50895277845, "path": ".github/workflows/mutation.yml", "status": "completed", "conclusion": "success", "head_sha": "{{shaV1121}}" },
				    { "id": 50659950184, "path": ".github/workflows/mutation.yml", "status": "completed", "conclusion": "success", "head_sha": "{{shaV1120}}" },
				    { "id": 50600000000, "path": ".github/workflows/ci.yml", "status": "completed", "conclusion": "success", "head_sha": "{{shaV1120}}" }
				  ]
				}
				""");

				File.WriteAllText(prevRelPath, """
				[
				  {
				    "tag_name": "v1.13.0",
				    "draft": false,
				    "prerelease": false,
				    "published_at": "2026-12-22T14:44:23Z",
				    "body": "### Build and Verification\n  - Full unfiltered xUnit suite (`714/714 passed (0 skipped)`) with Coverlet Cobertura coverage report\n  - Coverage summary (solution): Lines 80.69% (17500/21688), Branches 68.80% (7300/10610)\n  - Mutation testing (report-only, 15 files): 94.55% killed (2445/2586, 10 timeouts; 95.00% detected, 2457/2586)\n",
				    "assets": [
				      { "name": "MediaPlayer-1.13.0-win-x64.zip", "size": 204589659 }
				    ]
				  }
				]
				""");

				var batch = RunPowerShellBatch(tempDir, new List<(string Id, string ScriptPath, System.Collections.Generic.Dictionary<string, object> Params)>
				{
					("select", selectorScript, new System.Collections.Generic.Dictionary<string, object>
					{
						["RunsJsonPath"] = runsPath,
						["ReleasedShasCsv"] = $"{shaV1130},{shaV1121},{shaV1120}",
						["BeforeRunId"] = 51999999999L,
						["ExcludeCommitSha"] = shaCandidate,
						["Limit"] = 3,
						["OutJsonPath"] = selectedPath
					}),
					("cmp_90", cmpScript, new System.Collections.Generic.Dictionary<string, object>
					{
						["PreviousReleaseJsonPath"] = prevRelPath,
						["TestSummary"] = "735/735 passed (0 skipped)",
						["CoverageSummary"] = "Coverage summary (solution): Lines 81.00% (17600/21728), Branches 69.60% (7400/10632)",
						["MutationSummary"] = "Mutation testing (report-only, 15 files): 90.00% killed (2327/2586, 10 timeouts; 90.40% detected, 2338/2586)",
						["BaselineMutationKilledPcts"] = "94.55,94.17,94.25",
						["ZipBytes"] = 204580000L,
						["OutMarkdownPath"] = regMd,
						["OutJsonPath"] = regJson
					}),
					("cmp_9430", cmpScript, new System.Collections.Generic.Dictionary<string, object>
					{
						["PreviousReleaseJsonPath"] = prevRelPath,
						["TestSummary"] = "735/735 passed (0 skipped)",
						["CoverageSummary"] = "Coverage summary (solution): Lines 81.00% (17600/21728), Branches 69.60% (7400/10632)",
						["MutationSummary"] = "Mutation testing (report-only, 15 files): 94.30% killed (2439/2586, 10 timeouts; 94.70% detected, 2449/2586)",
						["BaselineMutationKilledPcts"] = "94.55,94.17,94.25",
						["ZipBytes"] = 204580000L,
						["OutMarkdownPath"] = varMd,
						["OutJsonPath"] = varJson
					})
				});

				Assert.True(batch["select"].Passed, $"select failed: {batch["select"].Output}");
				Assert.Contains("RELEASED_MUTATION_RUNS_SELECTED=3 released_shas=3", batch["select"].Output, StringComparison.Ordinal);
				using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(selectedPath)))
				{
					var ids = doc.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).ToList();
					Assert.Equal(new long[] { 51072566529L, 50895277845L, 50659950184L }, ids);
					Assert.DoesNotContain(50955348416L, ids);
					Assert.DoesNotContain(51999999999L, ids);
				}

				Assert.True(batch["cmp_90"].Passed, $"cmp_90 failed: {batch["cmp_90"].Output}");
				Assert.Contains("RELEASE_COMPARISON_OK=True previous=v1.13.0 regressions=1 metrics=mutation_killed", batch["cmp_90"].Output, StringComparison.Ordinal);
				var regMdText = File.ReadAllText(regMd);
				Assert.Contains("last 3 released baseline runs: 94.17%-94.55%, regression", regMdText, StringComparison.Ordinal);
				Assert.Contains("Measured regressions against `v1.13.0`: Mutation score (killed).", regMdText, StringComparison.Ordinal);
				using (var regDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(regJson)))
				{
					var mut = regDoc.RootElement.GetProperty("metrics").EnumerateArray().Single(e => e.GetProperty("key").GetString() == "mutation_killed");
					Assert.True(mut.GetProperty("isRegression").GetBoolean());
					Assert.False(mut.GetProperty("withinVariation").GetBoolean());
					Assert.Equal("94.17%-94.55%", mut.GetProperty("recentRange").GetString());
				}

				Assert.True(batch["cmp_9430"].Passed, $"cmp_9430 failed: {batch["cmp_9430"].Output}");
				Assert.Contains("regressions=0", batch["cmp_9430"].Output, StringComparison.Ordinal);
				using (var varDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(varJson)))
				{
					var mut = varDoc.RootElement.GetProperty("metrics").EnumerateArray().Single(e => e.GetProperty("key").GetString() == "mutation_killed");
					Assert.False(mut.GetProperty("isRegression").GetBoolean());
					Assert.True(mut.GetProperty("withinVariation").GetBoolean());
				}
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void TestPublishedReleaseDigestScript_LogsDigestMatchAndFailsOnMismatch()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Test-PublishedReleaseDigest.ps1");
			Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");

			var tempDir = Path.Combine(Path.GetTempPath(), $"PublishedDigestTest_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				const string zipName = "MediaPlayer-1.12.1-win-x64.zip";
				var goodZip = Path.Combine(tempDir, zipName);
				var badZip = Path.Combine(tempDir, "bad.zip");
				File.WriteAllBytes(goodZip, new byte[] { 1, 2, 3, 4, 5, 6 });
				File.WriteAllBytes(badZip, new byte[] { 1, 2, 3, 4, 5, 7 });

				var goodHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(goodZip)));
				var badHash = new string('0', 64);
				var sumsPath = Path.Combine(tempDir, "SHA256SUMS.txt");
				File.WriteAllText(sumsPath, $"{goodHash}  {zipName}\n");

				var results = RunPowerShellBatch(tempDir, new List<(string Id, string ScriptPath, System.Collections.Generic.Dictionary<string, object> Params)>
				{
					("match", scriptPath, new System.Collections.Generic.Dictionary<string, object>
					{
						["TagName"] = "v1.12.1",
						["ZipName"] = zipName,
						["ChecksumsPath"] = sumsPath,
						["LocalZipPathForTests"] = goodZip,
						["ExpectedAssetDigestForTests"] = $"sha256:{goodHash}"
					}),
					("bad_zip", scriptPath, new System.Collections.Generic.Dictionary<string, object>
					{
						["TagName"] = "v1.12.1",
						["ZipName"] = zipName,
						["ChecksumsPath"] = sumsPath,
						["LocalZipPathForTests"] = badZip,
						["ExpectedAssetDigestForTests"] = $"sha256:{goodHash}"
					}),
					("bad_api", scriptPath, new System.Collections.Generic.Dictionary<string, object>
					{
						["TagName"] = "v1.12.1",
						["ZipName"] = zipName,
						["ChecksumsPath"] = sumsPath,
						["LocalZipPathForTests"] = goodZip,
						["ExpectedAssetDigestForTests"] = $"sha256:{badHash}"
					})
				});

				Assert.True(results["match"].Passed, $"Expected matching digest to pass: {results["match"].Output}");
				Assert.Contains("DIGEST_MATCH=True", results["match"].Output, StringComparison.Ordinal);

				Assert.False(results["bad_zip"].Passed, "Expected mismatched zip bytes to fail.");
				Assert.Contains("DIGEST_MATCH=False", results["bad_zip"].Output, StringComparison.Ordinal);

				Assert.False(results["bad_api"].Passed, "Expected mismatched API digest to fail.");
				Assert.Contains("DIGEST_MATCH=False", results["bad_api"].Output, StringComparison.Ordinal);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void MutationWorkflowConfigs_CoverEveryPlaylistDatabasePartialWithoutOverlap()
		{
			var repoRoot = FindRepoRoot();
			var workflowPath = Path.Combine(repoRoot, ".github", "workflows", "mutation.yml");
			var testsDir = Path.Combine(repoRoot, "tests", "MediaPlayer.Tests");
			var playlistDir = Path.Combine(repoRoot, "src", "MediaPlayer", "Playlist");
			Assert.True(File.Exists(workflowPath), $"Missing {workflowPath}");

			var yaml = File.ReadAllText(workflowPath);
			Assert.DoesNotContain("stryker-db.json", yaml, StringComparison.Ordinal);
			var configNames = Regex.Matches(yaml, @"--config-file\s+([^\s]+)")
				.Select(m => m.Groups[1].Value)
				.ToList();
			Assert.Equal(20, configNames.Count);
			Assert.Contains("stryker-db-core.json", configNames);
			Assert.Contains("stryker-db-schema.json", configNames);
			Assert.Contains("stryker-db-media.json", configNames);
			Assert.Contains("stryker-db-recovery.json", configNames);
			Assert.Contains("stryker-db-recovery-reads.json", configNames);
			Assert.Contains("stryker-db-recovery-user-reads.json", configNames);
			Assert.Contains("stryker-db-recovery-scans.json", configNames);
			Assert.Contains("stryker-db-watch-history.json", configNames);
			Assert.Contains("stryker-db-own-order.json", configNames);
			Assert.Contains("stryker-db-bookmarks.json", configNames);
			Assert.Contains("stryker-db-moved.json", configNames);
			Assert.Contains("stryker-db-faces.json", configNames);
			Assert.Contains("stryker-db-fallback.json", configNames);
			Assert.Contains("stryker-db-fallback-records.json", configNames);
			Assert.False(File.Exists(Path.Combine(testsDir, "stryker-db.json")), "Old monolithic stryker-db.json should be removed.");

			var dbFilesOnDisk = Directory.EnumerateFiles(playlistDir, "PlaylistDatabase*.cs")
				.Select(Path.GetFileName)
				.Where(n => n != null)
				.Select(n => n!)
				.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
				.ToList();
			Assert.Equal(
				new[] { "PlaylistDatabase.Bookmarks.cs", "PlaylistDatabase.cs", "PlaylistDatabase.FaceSubjects.cs", "PlaylistDatabase.MediaFiles.cs", "PlaylistDatabase.MovedFiles.cs", "PlaylistDatabase.OwnOrder.cs", "PlaylistDatabase.Recovery.cs", "PlaylistDatabase.RecoveryReads.cs", "PlaylistDatabase.RecoveryScans.cs", "PlaylistDatabase.RecoveryUserReads.cs", "PlaylistDatabase.Relink.cs", "PlaylistDatabase.Schema.cs", "PlaylistDatabase.TrackPreferences.cs", "PlaylistDatabase.WatchHistory.cs" },
				dbFilesOnDisk);
			Assert.True(File.Exists(Path.Combine(playlistDir, "SqliteBtreeFallbackReader.cs")), "Missing SqliteBtreeFallbackReader.cs.");

			var dbCoverageCounts = dbFilesOnDisk
				.Append("SqliteBtreeFallbackReader.cs")
				.Append("SqliteBtreeFallbackReader.Records.cs")
				.ToDictionary(n => n, _ => 0, StringComparer.OrdinalIgnoreCase);
			foreach (var configName in configNames)
			{
				var cfgPath = Path.Combine(testsDir, configName);
				Assert.True(File.Exists(cfgPath), $"Missing Stryker config {cfgPath}");
				using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
				var mutate = doc.RootElement.GetProperty("stryker-config").GetProperty("mutate");
				Assert.True(mutate.GetArrayLength() > 0, $"Empty mutate list in {configName}");
				foreach (var item in mutate.EnumerateArray())
				{
					var pattern = item.GetString() ?? string.Empty;
					var fileName = Path.GetFileName(pattern.Replace('\\', '/'));
					if (dbCoverageCounts.ContainsKey(fileName))
					{
						dbCoverageCounts[fileName]++;
					}
				}
			}

			foreach (var pair in dbCoverageCounts)
			{
				Assert.Equal(1, pair.Value);
			}
		}

		[Fact]
		public void FormatMutationReleaseSummary_AggregatesSplitPlaylistDatabaseParts()
		{
			var repoRoot = FindRepoRoot();
			var fmtScript = Path.Combine(repoRoot, "tools", "Format-MutationReleaseSummary.ps1");
			var tempDir = Path.Combine(Path.GetTempPath(), $"MutSplitSummary_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				void WriteReport(string subdir, string json)
				{
					var dir = Path.Combine(tempDir, subdir);
					Directory.CreateDirectory(dir);
					File.WriteAllText(Path.Combine(dir, "mutation-report.json"), json);
				}

				WriteReport("database-core", """
				{
				  "files": {
				    "src/PlaylistDatabase.cs": {
				      "mutants": [
				        { "status": "Killed" },
				        { "status": "Timeout" }
				      ]
				    }
				  }
				}
				""");
				WriteReport("database-bookmarks", """
				{
				  "files": {
				    "src/PlaylistDatabase.Bookmarks.cs": {
				      "mutants": [
				        { "status": "Killed" },
				        { "status": "Survived" }
				      ]
				    }
				  }
				}
				""");
				WriteReport("database-faces", """
				{
				  "files": {
				    "src/PlaylistDatabase.FaceSubjects.cs": {
				      "mutants": [
				        { "status": "Killed" },
				        { "status": "NoCoverage" }
				      ]
				    }
				  }
				}
				""");
				WriteReport("database-recovery", """
				{
				  "files": {
				    "src/PlaylistDatabase.Recovery.cs": {
				      "mutants": [
				        { "status": "Killed" },
				        { "status": "Killed" }
				      ]
				    }
				  }
				}
				""");
				WriteReport("other", """
				{
				  "files": {
				    "src/Other.cs": {
				      "mutants": [
				        { "status": "Killed" },
				        { "status": "Killed" }
				      ]
				    }
				  }
				}
				""");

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
				psi.ArgumentList.Add(fmtScript);
				psi.ArgumentList.Add("-ArtifactsRoot");
				psi.ArgumentList.Add(tempDir);
				psi.ArgumentList.Add("-RunUrl");
				psi.ArgumentList.Add("https://example.invalid/mut/10");
				using var proc = Process.Start(psi)!;
				var stdout = proc.StandardOutput.ReadToEnd();
				var stderr = proc.StandardError.ReadToEnd();
				Assert.True(proc.WaitForExit(30_000));
				Assert.True(proc.ExitCode == 0, $"Format-MutationReleaseSummary failed: {stderr}");
				Assert.Contains("5 files): 70.00% killed (7/10, 1 timeouts; 80.00% detected, 8/10; `PlaylistDatabase*.cs` 62.50% killed (5/8, 1 timeouts; 75.00% detected, 6/8)) (https://example.invalid/mut/10)", stdout, StringComparison.Ordinal);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void TestDocsParityScript_PassesOnRepository()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Test-DocsParity.ps1");
			var psi = new ProcessStartInfo("pwsh")
			{
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true
			};
			psi.ArgumentList.Add("-NonInteractive");
			psi.ArgumentList.Add("-NoProfile");
			psi.ArgumentList.Add("-File");
			psi.ArgumentList.Add(scriptPath);
			psi.ArgumentList.Add("-RepoRoot");
			psi.ArgumentList.Add(repoRoot);
			using var proc = Process.Start(psi)!;
			var stdout = proc.StandardOutput.ReadToEnd();
			var stderr = proc.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(30_000), "Test-DocsParity.ps1 timed out.");
			Assert.True(proc.ExitCode == 0 && stdout.Contains("DOCS_PARITY_OK=True", StringComparison.Ordinal),
				$"Test-DocsParity.ps1 failed ({proc.ExitCode}): {stdout} {stderr}");
		}

		[Fact]
		public void FindSameTreeRunScript_AcceptsMatchingFullRunAndRejectsSkippedWrongTreeOrFailed()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Find-SameTreeRun.ps1");
			var tempDir = Path.Combine(Path.GetTempPath(), $"SameTree_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				const string treeA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
				const string treeB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
				const string shaFull = "1111111111111111111111111111111111111111";
				const string shaDraft = "2222222222222222222222222222222222222222";
				const string shaOther = "3333333333333333333333333333333333333333";
				const string shaFail = "4444444444444444444444444444444444444444";

				var runsPath = Path.Combine(tempDir, "runs.json");
				var treesPath = Path.Combine(tempDir, "trees.json");
				var jobsPath = Path.Combine(tempDir, "jobs.json");

				File.WriteAllText(runsPath, $$"""
				[
				  { "id": 1004, "path": ".github/workflows/ci.yml", "status": "completed", "conclusion": "success", "head_sha": "{{shaDraft}}", "html_url": "https://example.invalid/runs/1004" },
				  { "id": 1003, "path": ".github/workflows/ci.yml", "status": "completed", "conclusion": "success", "head_sha": "{{shaFail}}", "html_url": "https://example.invalid/runs/1003" },
				  { "id": 1002, "path": ".github/workflows/ci.yml", "status": "completed", "conclusion": "success", "head_sha": "{{shaOther}}", "html_url": "https://example.invalid/runs/1002" },
				  { "id": 1001, "path": ".github/workflows/ci.yml", "status": "completed", "conclusion": "success", "head_sha": "{{shaFull}}", "html_url": "https://example.invalid/runs/1001" }
				]
				""");
				File.WriteAllText(treesPath, $$"""
				{
				  "{{shaFull}}": "{{treeA}}",
				  "{{shaDraft}}": "{{treeA}}",
				  "{{shaOther}}": "{{treeB}}",
				  "{{shaFail}}": "{{treeA}}"
				}
				""");
				File.WriteAllText(jobsPath, """
				{
				  "1004": [
				    { "name": "Build and test", "status": "completed", "conclusion": "success" },
				    { "name": "Face accuracy floor check", "status": "completed", "conclusion": "skipped" },
				    { "name": "Publish and smoke-test win-x64", "status": "completed", "conclusion": "skipped" }
				  ],
				  "1003": [
				    { "name": "Build and test", "status": "completed", "conclusion": "success" },
				    { "name": "Face accuracy floor check", "status": "completed", "conclusion": "failure" },
				    { "name": "Publish and smoke-test win-x64", "status": "completed", "conclusion": "success" }
				  ],
				  "1002": [
				    { "name": "Build and test", "status": "completed", "conclusion": "success" },
				    { "name": "Face accuracy floor check", "status": "completed", "conclusion": "success" },
				    { "name": "Publish and smoke-test win-x64", "status": "completed", "conclusion": "success" }
				  ],
				  "1001": [
				    { "name": "Build and test", "status": "completed", "conclusion": "success" },
				    { "name": "Face accuracy floor check", "status": "completed", "conclusion": "success" },
				    { "name": "Publish and smoke-test win-x64", "status": "completed", "conclusion": "success" }
				  ]
				}
				""");

				(int Exit, string StdOut, string StdErr) Invoke(string tree)
				{
					var psi = new ProcessStartInfo("pwsh")
					{
						UseShellExecute = false,
						RedirectStandardOutput = true,
						RedirectStandardError = true,
						CreateNoWindow = true
					};
					psi.Environment["NO_COLOR"] = "1";
					psi.ArgumentList.Add("-NonInteractive");
					psi.ArgumentList.Add("-NoProfile");
					psi.ArgumentList.Add("-File");
					psi.ArgumentList.Add(scriptPath);
					psi.ArgumentList.Add("-WorkflowPath");
					psi.ArgumentList.Add(".github/workflows/ci.yml");
					psi.ArgumentList.Add("-TreeSha");
					psi.ArgumentList.Add(tree);
					psi.ArgumentList.Add("-RequiredJobs");
					psi.ArgumentList.Add("Build and test");
					psi.ArgumentList.Add("-RunsJsonPath");
					psi.ArgumentList.Add(runsPath);
					psi.ArgumentList.Add("-CommitTreesJsonPath");
					psi.ArgumentList.Add(treesPath);
					psi.ArgumentList.Add("-JobsJsonMapPath");
					psi.ArgumentList.Add(jobsPath);
					// Also test passing all three jobs through a pwsh wrapper command.
					var wrapperPsi = new ProcessStartInfo("pwsh")
					{
						UseShellExecute = false,
						RedirectStandardOutput = true,
						RedirectStandardError = true,
						CreateNoWindow = true
					};
					psi.Environment["NO_COLOR"] = "1";
					wrapperPsi.ArgumentList.Add("-NonInteractive");
					wrapperPsi.ArgumentList.Add("-NoProfile");
					wrapperPsi.ArgumentList.Add("-Command");
					wrapperPsi.ArgumentList.Add(
						$"& '{scriptPath.Replace("'", "''")}' -WorkflowPath '.github/workflows/ci.yml' -TreeSha '{tree}' " +
						"-RequiredJobs @('Build and test','Face accuracy floor check','Publish and smoke-test win-x64') " +
						$"-RunsJsonPath '{runsPath.Replace("'", "''")}' -CommitTreesJsonPath '{treesPath.Replace("'", "''")}' -JobsJsonMapPath '{jobsPath.Replace("'", "''")}'");
					using var p = Process.Start(wrapperPsi)!;
					var o = p.StandardOutput.ReadToEnd();
					var e = p.StandardError.ReadToEnd();
					Assert.True(p.WaitForExit(30_000));
					return (p.ExitCode, o, e);
				}

				var match = Invoke(treeA);
				Assert.True(match.Exit == 0, match.StdErr);
				Assert.Contains("SAME_TREE_RUN_FOUND=True", match.StdOut, StringComparison.Ordinal);
				Assert.Contains("SAME_TREE_RUN_ID=1001", match.StdOut, StringComparison.Ordinal);

				var miss = Invoke("cccccccccccccccccccccccccccccccccccccccc");
				Assert.True(miss.Exit == 0, miss.StdErr);
				Assert.Contains("SAME_TREE_RUN_FOUND=False", miss.StdOut, StringComparison.Ordinal);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Theory]
		[InlineData("v1.16.1", false)]
		[InlineData("v1.17.0", false)]
		[InlineData("v1.18.0", true)]
		[InlineData("v1.19.0", true)]
		[InlineData("v2.0.0", true)]
		public void GetRequiredCiJobsScript_AsksForMeasurementsAfterRelease117(string tag, bool measurementsRequired)
		{
			var (exitCode, output) = RunGetRequiredCiJobs(tag);
			Assert.True(exitCode == 0, output);
			var expected = measurementsRequired
				? new[] { "Build and test", "Media measurements", "Face accuracy floor check", "Publish and smoke-test win-x64" }
				: new[] { "Build and test", "Face accuracy floor check", "Publish and smoke-test win-x64" };
			Assert.Equal(expected, output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

			var releaseYaml = File.ReadAllText(Path.Combine(FindRepoRoot(), ".github", "workflows", "release.yml"));
			Assert.Contains("-RequiredJobs @(& ./tools/Get-RequiredCiJobs.ps1 -ReleaseTag $prevTagName)", releaseYaml, StringComparison.Ordinal);
			Assert.DoesNotContain("@('Build and test', 'Face accuracy floor check'", releaseYaml, StringComparison.Ordinal);
		}

		[Fact]
		public void GetRequiredCiJobsScript_RefusesATagThatIsNoRelease()
		{
			Assert.NotEqual(0, RunGetRequiredCiJobs("v1.17").ExitCode);
		}

		private static (int ExitCode, string Output) RunGetRequiredCiJobs(string tag)
		{
			var psi = new ProcessStartInfo("pwsh")
			{
				UseShellExecute = false,
				RedirectStandardOutput = true,
				CreateNoWindow = true
			};
			foreach (var arg in new[] { "-NonInteractive", "-NoProfile", "-File", Path.Combine(FindRepoRoot(), "tools", "Get-RequiredCiJobs.ps1"), "-ReleaseTag", tag })
			{
				psi.ArgumentList.Add(arg);
			}
			using var process = Process.Start(psi)!;
			var output = process.StandardOutput.ReadToEnd();
			Assert.True(process.WaitForExit(30_000), "Get-RequiredCiJobs.ps1 timed out.");
			return (process.ExitCode, output);
		}

		[Fact]
		public void FindSameTreeRunWorkflows_InvokeInProcessAndPreserveCommaContainingJobNames()
		{
			var repoRoot = FindRepoRoot();
			var workflowsDir = Path.Combine(repoRoot, ".github", "workflows");
			var badFileInvocation = new Regex(@"pwsh\b.*-File\b.*Find-SameTreeRun\.ps1", RegexOptions.IgnoreCase);
			foreach (var wfPath in Directory.EnumerateFiles(workflowsDir, "*.*")
				.Where(p => p.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)))
			{
				var lines = File.ReadAllLines(wfPath);
				for (int i = 0; i < lines.Length; i++)
				{
					Assert.False(
						badFileInvocation.IsMatch(lines[i]),
						$"{Path.GetFileName(wfPath)}:{i + 1} must invoke Find-SameTreeRun.ps1 in-process (& ./tools/Find-SameTreeRun.ps1), not through pwsh -File: {lines[i]}");
				}
			}

			var scriptPath = Path.Combine(repoRoot, "tools", "Find-SameTreeRun.ps1");
			var tempDir = Path.Combine(Path.GetTempPath(), $"SameTreeArray_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				const string treeMatch = "dddddddddddddddddddddddddddddddddddddddd";
				const string treeMissingCommaJob = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
				const string shaMatch = "5555555555555555555555555555555555555555";
				const string shaMissing = "6666666666666666666666666666666666666666";

				var runsPath = Path.Combine(tempDir, "runs.json");
				var treesPath = Path.Combine(tempDir, "trees.json");
				var jobsPath = Path.Combine(tempDir, "jobs.json");

				File.WriteAllText(runsPath, $$"""
				[
				  { "id": 2002, "path": ".github/workflows/mutation.yml", "status": "completed", "conclusion": "success", "head_sha": "{{shaMissing}}", "html_url": "https://example.invalid/runs/2002" },
				  { "id": 2001, "path": ".github/workflows/mutation.yml", "status": "completed", "conclusion": "success", "head_sha": "{{shaMatch}}", "html_url": "https://example.invalid/runs/2001" }
				]
				""");
				File.WriteAllText(treesPath, $$"""
				{
				  "{{shaMatch}}": "{{treeMatch}}",
				  "{{shaMissing}}": "{{treeMissingCommaJob}}"
				}
				""");
				File.WriteAllText(jobsPath, """
				{
				  "2001": [
				    { "name": "Build and test", "status": "completed", "conclusion": "success" },
				    { "name": "Mutation (settings & paths)", "status": "completed", "conclusion": "success" },
				    { "name": "Publish and smoke-test win-x64", "status": "completed", "conclusion": "success" }
				  ],
				  "2002": [
				    { "name": "Build and test", "status": "completed", "conclusion": "success" },
				    { "name": "Mutation (settings & paths)", "status": "completed", "conclusion": "skipped" },
				    { "name": "Publish and smoke-test win-x64", "status": "completed", "conclusion": "success" }
				  ]
				}
				""");

				(int Exit, string StdOut, string StdErr) InvokeInProcess(string tree)
				{
					var psi = new ProcessStartInfo("pwsh")
					{
						UseShellExecute = false,
						RedirectStandardOutput = true,
						RedirectStandardError = true,
						CreateNoWindow = true
					};
					psi.Environment["NO_COLOR"] = "1";
					psi.ArgumentList.Add("-NonInteractive");
					psi.ArgumentList.Add("-NoProfile");
					psi.ArgumentList.Add("-Command");
					psi.ArgumentList.Add(
						$"& '{scriptPath.Replace("'", "''")}' -WorkflowPath '.github/workflows/mutation.yml' -TreeSha '{tree}' " +
						"-RequiredJobs @('Build and test', 'Mutation (settings & paths)', 'Publish and smoke-test win-x64') " +
						$"-RunsJsonPath '{runsPath.Replace("'", "''")}' -CommitTreesJsonPath '{treesPath.Replace("'", "''")}' -JobsJsonMapPath '{jobsPath.Replace("'", "''")}'; " +
						"exit $LASTEXITCODE");
					using var p = Process.Start(psi)!;
					var o = p.StandardOutput.ReadToEnd();
					var e = p.StandardError.ReadToEnd();
					Assert.True(p.WaitForExit(30_000));
					return (p.ExitCode, o, e);
				}

				var found = InvokeInProcess(treeMatch);
				Assert.True(found.Exit == 0, found.StdErr);
				Assert.Contains("SAME_TREE_RUN_FOUND=True", found.StdOut, StringComparison.Ordinal);
				Assert.Contains("SAME_TREE_RUN_ID=2001", found.StdOut, StringComparison.Ordinal);

				var rejected = InvokeInProcess(treeMissingCommaJob);
				Assert.True(rejected.Exit == 0, rejected.StdErr);
				Assert.Contains("SAME_TREE_RUN_FOUND=False", rejected.StdOut, StringComparison.Ordinal);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void TestReleasePushGate_AcceptsSameTreeFullRunAndRejectsSkippedOnly()
		{
			var repoRoot = FindRepoRoot();
			var gateScript = Path.Combine(repoRoot, "tools", "Test-ReleasePushGate.ps1");
			var tempDir = Path.Combine(Path.GetTempPath(), $"PushGate_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				const string tree = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
				const string shaMain = "5555555555555555555555555555555555555555";
				const string shaPr = "6666666666666666666666666666666666666666";

				var runsPath = Path.Combine(tempDir, "runs.json");
				var treesPath = Path.Combine(tempDir, "trees.json");
				var jobsPassPath = Path.Combine(tempDir, "jobs_pass.json");
				var jobsSkipPath = Path.Combine(tempDir, "jobs_skip.json");

				File.WriteAllText(runsPath, $$"""
				[
				  { "id": 2001, "path": ".github/workflows/ci.yml", "event": "push", "status": "completed", "conclusion": "success", "head_sha": "{{shaMain}}", "html_url": "https://example.invalid/runs/2001" },
				  { "id": 2002, "path": ".github/workflows/codeql.yml", "event": "push", "status": "completed", "conclusion": "success", "head_sha": "{{shaMain}}", "html_url": "https://example.invalid/runs/2002" },
				  { "id": 1901, "path": ".github/workflows/ci.yml", "event": "pull_request", "status": "completed", "conclusion": "success", "head_sha": "{{shaPr}}", "html_url": "https://example.invalid/runs/1901" },
				  { "id": 1902, "path": ".github/workflows/codeql.yml", "event": "pull_request", "status": "completed", "conclusion": "success", "head_sha": "{{shaPr}}", "html_url": "https://example.invalid/runs/1902" }
				]
				""");
				File.WriteAllText(treesPath, $$"""
				{
				  "{{shaMain}}": "{{tree}}",
				  "{{shaPr}}": "{{tree}}"
				}
				""");
				File.WriteAllText(jobsPassPath, """
				{
				  "2001": [
				    { "name": "Check tree and changes", "status": "completed", "conclusion": "success" },
				    { "name": "Build and test", "status": "completed", "conclusion": "skipped" }
				  ],
				  "2002": [
				    { "name": "Check tree and changes", "status": "completed", "conclusion": "success" },
				    { "name": "Analyze (C#)", "status": "completed", "conclusion": "skipped" }
				  ],
				  "1901": [
				    { "name": "Build and test", "status": "completed", "conclusion": "success" },
				    { "name": "Media measurements", "status": "completed", "conclusion": "success" },
				    { "name": "Face accuracy floor check", "status": "completed", "conclusion": "success" },
				    { "name": "Publish and smoke-test win-x64", "status": "completed", "conclusion": "success" }
				  ],
				  "1902": [
				    { "name": "Analyze (C#)", "status": "completed", "conclusion": "success" }
				  ]
				}
				""");
				File.WriteAllText(jobsSkipPath, """
				{
				  "2001": [
				    { "name": "Check tree and changes", "status": "completed", "conclusion": "success" },
				    { "name": "Build and test", "status": "completed", "conclusion": "skipped" }
				  ],
				  "2002": [
				    { "name": "Check tree and changes", "status": "completed", "conclusion": "success" },
				    { "name": "Analyze (C#)", "status": "completed", "conclusion": "skipped" }
				  ],
				  "1901": [
				    { "name": "Build and test", "status": "completed", "conclusion": "success" },
				    { "name": "Media measurements", "status": "completed", "conclusion": "skipped" },
				    { "name": "Face accuracy floor check", "status": "completed", "conclusion": "skipped" },
				    { "name": "Publish and smoke-test win-x64", "status": "completed", "conclusion": "skipped" }
				  ],
				  "1902": [
				    { "name": "Analyze (C#)", "status": "completed", "conclusion": "skipped" }
				  ]
				}
				""");

				(int Exit, string StdOut, string StdErr) RunGate(string jobsFile)
				{
					var psi = new ProcessStartInfo("pwsh")
					{
						UseShellExecute = false,
						RedirectStandardOutput = true,
						RedirectStandardError = true,
						CreateNoWindow = true
					};
					psi.Environment["NO_COLOR"] = "1";
					psi.ArgumentList.Add("-NonInteractive");
					psi.ArgumentList.Add("-NoProfile");
					psi.ArgumentList.Add("-File");
					psi.ArgumentList.Add(gateScript);
					psi.ArgumentList.Add("-Repository");
					psi.ArgumentList.Add("mkduncan/Media-Player");
					psi.ArgumentList.Add("-CommitSha");
					psi.ArgumentList.Add(shaMain);
					psi.ArgumentList.Add("-WorkflowsDirectory");
					psi.ArgumentList.Add(Path.Combine(repoRoot, ".github", "workflows"));
					psi.ArgumentList.Add("-RunsJsonPath");
					psi.ArgumentList.Add(runsPath);
					psi.ArgumentList.Add("-CommitTreesJsonPath");
					psi.ArgumentList.Add(treesPath);
					psi.ArgumentList.Add("-JobsJsonMapPath");
					psi.ArgumentList.Add(jobsFile);
					using var p = Process.Start(psi)!;
					var o = p.StandardOutput.ReadToEnd();
					var e = p.StandardError.ReadToEnd();
					Assert.True(p.WaitForExit(30_000));
					return (p.ExitCode, o, e);
				}

				var jobsMissingMeasurementsPath = Path.Combine(tempDir, "jobs_missing_measurements.json");
				File.WriteAllText(jobsMissingMeasurementsPath, """
				{
				  "2001": [
				    { "name": "Check tree and changes", "status": "completed", "conclusion": "success" },
				    { "name": "Build and test", "status": "completed", "conclusion": "skipped" }
				  ],
				  "2002": [
				    { "name": "Check tree and changes", "status": "completed", "conclusion": "success" },
				    { "name": "Analyze (C#)", "status": "completed", "conclusion": "skipped" }
				  ],
				  "1901": [
				    { "name": "Build and test", "status": "completed", "conclusion": "success" },
				    { "name": "Media measurements", "status": "completed", "conclusion": "skipped" },
				    { "name": "Face accuracy floor check", "status": "completed", "conclusion": "success" },
				    { "name": "Publish and smoke-test win-x64", "status": "completed", "conclusion": "success" }
				  ],
				  "1902": [
				    { "name": "Analyze (C#)", "status": "completed", "conclusion": "success" }
				  ]
				}
				""");

				var ok = RunGate(jobsPassPath);
				Assert.True(ok.Exit == 0, $"{ok.StdOut} {ok.StdErr}");
				Assert.Contains("MAIN_CI_RUN_ID=1901", ok.StdOut, StringComparison.Ordinal);
				Assert.Contains("RELEASE_PUSH_GATE_PASSED=True", ok.StdOut, StringComparison.Ordinal);

				var bad = RunGate(jobsSkipPath);
				Assert.True(bad.Exit != 0, "Expected push gate to fail when only skipped runs exist on the tree.");

				var badMeasurements = RunGate(jobsMissingMeasurementsPath);
				Assert.True(badMeasurements.Exit != 0, "Expected push gate to fail when Media measurements was skipped.");
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void Workflows_EnforceCiBudgetAndTimeoutLimits()
		{
			var repoRoot = FindRepoRoot();
			var wfDir = Path.Combine(repoRoot, ".github", "workflows");
			foreach (var file in Directory.EnumerateFiles(wfDir, "*.yml"))
			{
				var text = File.ReadAllText(file);
				var matches = Regex.Matches(text, @"(?m)^\s*timeout-minutes:\s*(\d+)\s*$");
				Assert.True(matches.Count > 0, $"{Path.GetFileName(file)} is missing timeout-minutes.");
				foreach (Match m in matches)
				{
					int mins = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
					Assert.InRange(mins, 1, 60);
				}
			}

			var ciYaml = File.ReadAllText(Path.Combine(wfDir, "ci.yml"));
			Assert.Contains("types: [opened, synchronize, reopened, ready_for_review]", ciYaml, StringComparison.Ordinal);
			Assert.Contains("name: Build and test", ciYaml, StringComparison.Ordinal);
			Assert.Contains("name: Media measurements", ciYaml, StringComparison.Ordinal);
			Assert.Contains("name: Face accuracy floor check", ciYaml, StringComparison.Ordinal);
			Assert.Contains("name: Publish and smoke-test win-x64", ciYaml, StringComparison.Ordinal);
			Assert.True(Regex.Matches(ciYaml, @"!github\.event\.pull_request\.draft").Count >= 2);

			var codeqlYaml = File.ReadAllText(Path.Combine(wfDir, "codeql.yml"));
			Assert.Contains("types: [opened, synchronize, reopened, ready_for_review]", codeqlYaml, StringComparison.Ordinal);
			Assert.Contains("name: Analyze (C#)", codeqlYaml, StringComparison.Ordinal);
			Assert.Contains("!github.event.pull_request.draft", codeqlYaml, StringComparison.Ordinal);
		}

		[Fact]
		public void PushCheckedScript_ExistsAndNeverBuildsSolutionOrRunsTests()
		{
			var repoRoot = FindRepoRoot();
			var scriptPath = Path.Combine(repoRoot, "tools", "Push-Checked.ps1");
			Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");
			var script = File.ReadAllText(scriptPath);
			Assert.Contains("Test-DocsParity.ps1", script, StringComparison.Ordinal);
			Assert.Contains("src/MediaPlayer/MediaPlayer.csproj", script, StringComparison.Ordinal);
			Assert.Contains("tests/MediaPlayer.Tests/MediaPlayer.Tests.csproj", script, StringComparison.Ordinal);
			Assert.Contains("tests/MediaPlayer.Measurements/MediaPlayer.Measurements.csproj", script, StringComparison.Ordinal);
			Assert.Contains("^{commit}", script, StringComparison.Ordinal);
			Assert.Contains("--disable-build-servers", script, StringComparison.Ordinal);
			Assert.DoesNotContain("dotnet test", script, StringComparison.OrdinalIgnoreCase);
			Assert.DoesNotContain("dotnet build MediaPlayer.sln", script, StringComparison.OrdinalIgnoreCase);
			Assert.DoesNotContain("--force", script, StringComparison.OrdinalIgnoreCase);
		}

		[Fact]
		public void ReleaseMutationGate_RejectsPartialMutationRunsAndEnforcesMinReports()
		{
			var repoRoot = FindRepoRoot();
			var findScript = Path.Combine(repoRoot, "tools", "Find-SameTreeRun.ps1");
			var summaryScript = Path.Combine(repoRoot, "tools", "Format-MutationReleaseSummary.ps1");
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_mutgate_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				const string sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
				const string tree = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
				string[] requiredJobs =
				{
					"Mutation (filter parser & CSV)",
					"Mutation (default columns & sorting)",
					"Mutation (extended columns)",
					"Mutation (playlist readers & writers)",
					"Mutation (settings & paths)",
					"Mutation (sort & column model)",
					"Mutation (database core)",
					"Mutation (database schema)",
					"Mutation (database media files)",
					"Mutation (database quarantine & recovery)",
					"Mutation (database recovery reads)",
					"Mutation (database recovery of bookmarks, places & tracks)",
					"Mutation (database recovery scans)",
					"Mutation (what was seen)",
					"Mutation (own order & continue watching)",
					"Mutation (database bookmarks & positions)",
					"Mutation (database moved files & track choices)",
					"Mutation (database face subjects & relinking)",
					"Mutation (database B-tree fallback reader)",
					"Mutation (database B-tree fallback records)"
				};

				var runsPath = Path.Combine(tempDir, "runs.json");
				File.WriteAllText(runsPath, $$"""
					{"workflow_runs":[{"id":2001,"path":".github/workflows/mutation.yml","status":"completed","conclusion":"success","head_sha":"{{sha}}","html_url":"https://github.com/mkduncan/Media-Player/actions/runs/2001"}]}
					""");
				var treesPath = Path.Combine(tempDir, "trees.json");
				File.WriteAllText(treesPath, "{\"" + sha + "\":\"" + tree + "\"}");

				string MakeJobsJson(bool allSuccess)
				{
					var entries = new System.Collections.Generic.List<string>();
					foreach (var name in requiredJobs)
					{
						var conc = allSuccess || name == "Mutation (database B-tree fallback reader)" ? "success" : "skipped";
						entries.Add("{\"name\":\"" + name + "\",\"status\":\"completed\",\"conclusion\":\"" + conc + "\"}");
					}
					return "{\"2001\":[" + string.Join(",", entries) + "]}";
				}

				var jobsPartial = Path.Combine(tempDir, "jobs_partial.json");
				var jobsFull = Path.Combine(tempDir, "jobs_full.json");
				File.WriteAllText(jobsPartial, MakeJobsJson(false));
				File.WriteAllText(jobsFull, MakeJobsJson(true));

				string EscapePs(string s) => s.Replace("'", "''");
				(int Exit, string StdOut, string StdErr) RunFind(string jobsPath)
				{
					var reqLiteral = string.Join(",", System.Linq.Enumerable.Select(requiredJobs, j => "'" + EscapePs(j) + "'"));
					var cmd = $"& '{EscapePs(findScript)}' -WorkflowPath '.github/workflows/mutation.yml' -TreeSha '{tree}' -RequiredJobs @({reqLiteral}) -RunsJsonPath '{EscapePs(runsPath)}' -CommitTreesJsonPath '{EscapePs(treesPath)}' -JobsJsonMapPath '{EscapePs(jobsPath)}'";
					var psi = new ProcessStartInfo("pwsh")
					{
						UseShellExecute = false,
						RedirectStandardOutput = true,
						RedirectStandardError = true,
						CreateNoWindow = true
					};
					psi.Environment["NO_COLOR"] = "1";
					psi.ArgumentList.Add("-NonInteractive");
					psi.ArgumentList.Add("-NoProfile");
					psi.ArgumentList.Add("-Command");
					psi.ArgumentList.Add(cmd);
					using var p = Process.Start(psi)!;
					var o = p.StandardOutput.ReadToEnd();
					var e = p.StandardError.ReadToEnd();
					Assert.True(p.WaitForExit(30_000));
					return (p.ExitCode, o, e);
				}

				var partial = RunFind(jobsPartial);
				Assert.True(partial.Exit == 0, $"{partial.StdOut} {partial.StdErr}");
				Assert.Contains("SAME_TREE_RUN_FOUND=False", partial.StdOut, StringComparison.Ordinal);

				var full = RunFind(jobsFull);
				Assert.True(full.Exit == 0, $"{full.StdOut} {full.StdErr}");
				Assert.Contains("SAME_TREE_RUN_FOUND=True", full.StdOut, StringComparison.Ordinal);

				// Format-MutationReleaseSummary.ps1 -MinReports 20 must reject 1 report, default succeeds.
				var repDir = Path.Combine(tempDir, "mut-art", "stryker-database-fallback-report");
				Directory.CreateDirectory(repDir);
				File.WriteAllText(Path.Combine(repDir, "mutation-report.json"), """
					{"files":{"SqliteBtreeFallbackReader.cs":{"mutants":[{"status":"Killed"},{"status":"Survived"}]}}}
					""");
				var artRoot = Path.Combine(tempDir, "mut-art");

				(int Exit, string StdOut, string StdErr) RunSummary(int? minReports)
				{
					var psi = new ProcessStartInfo("pwsh")
					{
						UseShellExecute = false,
						RedirectStandardOutput = true,
						RedirectStandardError = true,
						CreateNoWindow = true
					};
					psi.Environment["NO_COLOR"] = "1";
					psi.ArgumentList.Add("-NonInteractive");
					psi.ArgumentList.Add("-NoProfile");
					psi.ArgumentList.Add("-File");
					psi.ArgumentList.Add(summaryScript);
					psi.ArgumentList.Add("-ArtifactsRoot");
					psi.ArgumentList.Add(artRoot);
					if (minReports.HasValue)
					{
						psi.ArgumentList.Add("-MinReports");
						psi.ArgumentList.Add(minReports.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
					}
					using var p = Process.Start(psi)!;
					var o = p.StandardOutput.ReadToEnd();
					var e = p.StandardError.ReadToEnd();
					Assert.True(p.WaitForExit(30_000));
					return (p.ExitCode, o, e);
				}

				var okSingle = RunSummary(null);
				Assert.True(okSingle.Exit == 0, $"{okSingle.StdOut} {okSingle.StdErr}");
				Assert.Contains("50.00% killed (1/2", okSingle.StdOut, StringComparison.Ordinal);

				var badPartial = RunSummary(20);
				Assert.True(badPartial.Exit != 0, "Expected -MinReports 20 to reject a single mutation report.");
				var combinedBad = Regex.Replace(
					Regex.Replace(badPartial.StdOut + badPartial.StdErr, @"\x1B\[[0-9;]*[A-Za-z]", string.Empty),
					@"(?:\r?\n\s*\|\s*|\s+)",
					" ");
				Assert.Contains("partial mutation run rejected", combinedBad, StringComparison.OrdinalIgnoreCase);

				// Verify release.yml enforces exact-commit 20-job validation and passes -MinReports 20.
				var relYaml = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "release.yml"));
				Assert.Contains("Skipping partial/incomplete mutation run", relYaml, StringComparison.Ordinal);
				Assert.Contains("-MinReports 20", relYaml, StringComparison.Ordinal);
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
