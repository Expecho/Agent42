# Scheduled reminders

The assistant can schedule a prompt to run later, even when you're not watching. When it fires, the assistant replies in that conversation, so the chat moves forward on its own.

## Set a reminder

Switch on the **Scheduling** tool (see [Tool selection](tool-selection.md)), then ask in plain language:

- "Remind me to stand up every 30 minutes."
- "Every weekday at 07:30, summarize my calendar."
- "Remind me tomorrow at 15:00 to call the dentist."
- "On the 1st of every month, ask me for my timesheet."

The assistant confirms when the reminder first fires and how often it repeats. Check that before you rely on it.

## Clock times and your timezone

A reminder can be due at a **clock time** in your own timezone, once or on a calendar: every day, every weekday (Mon-Fri), weekly on the days you name, or monthly, and "every 2 days / weeks / months". Daylight saving is handled, so 07:30 stays 07:30 where you are.

Your timezone is a setting: **Settings > Preferences > Timezone**. Your browser fills it in the first time it is empty, and you can change it there or press "Use this device's timezone". If it isn't set, the assistant tells you and offers a relative reminder ("in 20 minutes") instead.

- A reminder keeps the timezone it was created in. Changing your timezone later affects new reminders only.
- A reminder without "repeat" is a true **one-time** reminder: it fires once and is removed.
- The assistant's `get_date` answers in your timezone once it is set, so "tomorrow" means your tomorrow.

## Email watches

With a Gmail MCP server enabled for the chat (it needs `read_thread` and `search_email`), the assistant can keep an eye on your mailbox after the conversation ends: `watch_email_thread` follows one thread, `watch_email` follows a Gmail search ("from:bob"), `list_email_watches` and `cancel_email_watch` manage them. It uses the Scheduling switch; there is no separate one.

- The app checks Gmail itself about every **4 hours** (not sooner) and wakes the assistant **only when new mail arrived**. A check with nothing new costs no model call and sends no notification. Your own sent mail and drafts never count.
- The wake-up runs in the same conversation. The assistant may **draft** a reply in the thread, **never send** one: in that turn it can only read the mailbox, draft, and tell you the date. You get the usual "replied while you were away" push or chat-app message.
- A watch lasts 7 days by default (30 at most), stops after 20 wake-ups, and a chat allows 5 watches and 30 wake-ups in total. If Gmail can't be reached twice in a row you get one notification; reconnect the mail server in Settings.
- If a restart cuts a wake-up off, it is run once more (with a note to look for an existing draft first); cut off twice, it is dropped and you get a notification.
- Not available in incognito or GitHub Copilot chats. Mail text reaches your model provider, and a summary can reach your chat app if that chat delivers there. See [Long-term memory](long-term-memory.md): a watch turn neither recalls nor stores memory.

## When it fires

The stored instruction is sent to the assistant as if you had written it, and the answer is added to the conversation. If you're away and have push notifications set up, you can get a notification. See [Push notifications](push-notifications.md).

Reminders survive restarts, and each belongs to the conversation it was set in. If the app was down when a clock-time reminder was due, it still runs when it is at most **two hours** late (it checks in about once an hour after coming back). A later occurrence is skipped: a repeating reminder moves on to its next time, a one-time reminder is dropped (only the server log records it).

## Limits

- A relative reminder's shortest delay and repeat interval are **one minute**, and it always repeats on that interval. For a single reminder, use a clock time.
- A reminder runs without you, so it can't ask you questions or use your device location.
- A repeating reminder can lose a single occurrence if the app crashes at the moment it fires.

## Change or cancel

Ask the assistant to cancel a reminder by name, or to clear all of them. Reusing a name updates that reminder instead of adding a duplicate. Deleting the conversation removes its reminders.

## Privacy

A reminder turn sends the same content to your model provider as a normal turn. If [Long-term memory](long-term-memory.md) is on, reminder turns are included, even though you aren't present.
