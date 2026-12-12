# Chat View

## Overview
XAML view for the chat interface. Displays messages from multiple platforms with a send message input.

## Source Files
- **XAML:** `src/VyralBot.UI/Views/ChatView.xaml`
- **Code-behind:** `src/VyralBot.UI/Views/ChatView.xaml.cs`
- **DataContext:** `ChatViewModel`

## Features
- Message list with auto-scroll
- Platform selector dropdown
- Per-platform settings popups (Twitch, Kick, YouTube, TikTok)
- Message input with send button
- Badge display via `ChatMessage.BadgeImages`: uncached badge images load single-flight in the background (never on the caller thread) and publish frozen `BitmapImage`s via `PropertyChanged("BadgeImages")`; already-cached badges appear immediately

## All Files
| File | Description |
|------|-------------|
| `src/VyralBot.UI/Views/ChatView.xaml` | Chat view XAML |
| `src/VyralBot.UI/Views/ChatView.xaml.cs` | Code-behind |
