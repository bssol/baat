# Baat showcase kit

## Repository presentation

- Suggested name: `baat`
- Description: A real-time chat application built with .NET 10, Blazor WebAssembly, SignalR, and SQL Server.
- Topics: `dotnet`, `csharp`, `blazor`, `signalr`, `chat-application`, `sql-server`, `entity-framework-core`
- Select a license before describing the project as open source. MIT is one option if you intend to allow broad reuse; the owner should choose the terms.

## 60-second demo

1. 0–10 seconds: introduce Baat and show the chat interface.
2. 10–25 seconds: send a direct message between two separate browser sessions.
3. 25–40 seconds: show rich text or a pasted table, then edit a message.
4. 40–50 seconds: send/play a voice note and show a receipt or presence state.
5. 50–60 seconds: show the repository and invite feedback.

Use only dummy accounts and conversations. Close unrelated tabs and notifications. Verify each action before recording. Use Wali and Ali as demo display names. The README image is an AI-edited showcase adaptation of a previous test artifact, not evidence of a new browser test run.

## LinkedIn post draft

I built Baat, a real-time chat application using .NET 10, Blazor WebAssembly, SignalR, and SQL Server.

It brings together direct messages, channels, rich text and pasted tables, file sharing, and voice notes in a responsive interface.

The project uses separate Domain, Application, Infrastructure, API, and Client projects, with validation checks and a browser regression runner.

In the demo, I walk through the messaging experience and a few of the features implemented so far.

Source code and setup instructions: [replace with the published repository link]

I'd appreciate feedback on the user experience and code structure.

#DotNet #Blazor #SignalR #CSharp #SoftwareDevelopment

Before posting, add one specific lesson from your own experience. Do not claim production readiness, measured performance, or passing browser tests without corresponding evidence.

## Publish after local review

1. Review `git status`, `git diff --cached --stat`, and staged configuration. Confirm uploads, secrets, and generated files are excluded.
2. Choose the project license and confirm the commit author email is suitable for public history. A GitHub-provided noreply email is an option.
3. Create an empty public GitHub repository named `baat`, without generated README/license/gitignore files.
4. After committing reviewed files, run:

```powershell
git remote add origin https://github.com/YOUR_USERNAME/baat.git
git push -u origin main
```

5. Add the description and topics, check README rendering, and pin the repository on your profile.
6. Replace the draft's repository placeholder, attach your verified demo, and publish the LinkedIn post. Add the published post to your profile's Featured section.
