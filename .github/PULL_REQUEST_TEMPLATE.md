## Summary

- What changed and why.

## Related issues

- Closes # (if applicable)

## Verification

- [ ] `dotnet build MediaPlayer.sln` finishes with 0 warnings
- [ ] `dotnet test MediaPlayer.sln` passes completely
- [ ] For UI or playback changes, ran the app manually and exercised the change

## Checklist

- [ ] Commit messages and PR title follow Conventional Commits
- [ ] Keyboard shortcuts (`MainForm.KeyboardShortcuts` and `README.md`) and docs are updated if behavior changed
- [ ] No runtime data, caches, logs, or build artifacts (`*.db`, `*.log`, `artifacts/`) are included
