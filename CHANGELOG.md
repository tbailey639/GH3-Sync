# GH3-Sync 1.0.0

December 13 refresh

- Repeated lobby joins are grouped. When a relay request hits a rate limit, other requests to that friend wait.
- Queued songs stay available for retry. Keep Forever can reuse a completed download from the same session and friend.
- Interrupted installs stay temporary. Keep Forever reports a failed session save and lets you retry.
- Settings and song selection use switches with keyboard and controller focus indicators.
- Friend status updates use batched presence checks.

Earlier changes

- Choose a regular or trusted friend request. Existing friends can request trust from a profile.
- Keep songs from trusted friends without keeping temporary songs from the rest of the lobby.
- Resume queued transfers and retry interrupted session cleanup.
- Navigate menus with the left stick and scroll with the right stick.
