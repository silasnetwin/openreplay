# Clip workflow smoke test

Run on an unlocked Windows desktop:

```powershell
dotnet build .\tests\ClipWorkflowSmoke\ClipWorkflowSmoke.csproj -c Release -p:Platform=x64
dotnet .\tests\ClipWorkflowSmoke\bin\x64\Release\net8.0-windows\win-x64\ClipWorkflowSmoke.dll
```

The test briefly shows a synthetic capture window, starts an isolated
`Recorder`, saves a replay, and decodes trim and Discord exports. It adds a
silent audio stream for export checks; it does not play audio or touch existing
clips, app settings, or the user's normal recording buffer. It also checks the
clip editor's maximize/restore action. Artifacts are written to a unique
folder under `%LOCALAPPDATA%\Temp\OpenReplay\WorkflowSmoke`.
