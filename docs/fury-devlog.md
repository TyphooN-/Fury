# Reviving Fury: evidence for a Linux launcher

James’s [posts archive](https://jamerlybob.github.io/fury-devlog/posts/), read 2026-12-13 UTC.
All 21 posts (23,933 words by the site’s counts) agree across the three archive pages,
[posts feed](https://jamerlybob.github.io/fury-devlog/posts/index.xml) and
[sitemap](https://jamerlybob.github.io/fury-devlog/sitemap.xml). Dates below follow the author’s calendar.
This is a reading guide, not a mirror. Number 21 is the unnumbered follow-up.

## What to build and what to test

- **Target:** one person moving in `EL1_Mortem` with the existing [arena server](https://github.com/Jamerlybob/fury-server-re/blob/ecfe82a601aaca7c8fd5bd0268f12d02c2da653e/server/README.md), not the original MMO. The author reports a working local session and describes its actual launch path.[20][21]
- **Input:** a user-supplied installation matching build `35256`. The launch test was on Windows and the script packages use the `407/36` variant.[4][6] The posts provide neither an applicable disc-to-35256 update chain nor a verified Arch, Omarchy, Wine or Proton run.
- **Start:** use the game client and the local arena together. Do not start the old updater or ask for account details. The legacy launcher attempted extra web traffic; the direct session did not require the realm stub.[5][21]
- **Success:** distinguish server ready, map load, HUD, visible avatar and movement. A join is not enough.[10] A rendered map is not enough either.[18] In the arena, pull the camera back and check walking and animation.[20] Record the actual client version and environment with the result.
- **Limits:** no claim of combat, original account recovery, persistence or multiple real players. See [current server limits](https://github.com/Jamerlybob/fury-server-re/blob/ecfe82a601aaca7c8fd5bd0268f12d02c2da653e/server/README.md#known-and-open) and [repository status](https://github.com/Jamerlybob/fury-server-re/blob/ecfe82a601aaca7c8fd5bd0268f12d02c2da653e/README.md#where-it-is). Client tables alone cannot restore the missing rules.[8]

## Reading order

### Project and scope

**1. Preservation goal** · 2026-08-31 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/why-im-reviving-a-dead-mmo/)

Auran released its Brisbane-built PvP MMO in 2007 and closed it in 2008. James describes the cost and unfinished engine, then sets out to learn from a surviving install. It contains assets and compiled scripts, but no running service, server source, protocol manual or live reference captures. The roadmap is a list of goals, not features.[1]

**2. Permission** · 2026-09-04 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/i-emailed-the-guy-who-made-fury/)

James reports written encouragement from Auran co-founder Tony Hilliam for his personal, non-commercial effort, with the possibility of old archive discs. No such discs are supplied in this post. Treat this as the history of his project, not a public license to redistribute the game.[2]

### Inventory and compatibility

**3. What survived** · 2026-09-07 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/the-client-has-the-server-inside-it/)

The inventory separates executables, scripts and 6.4 GB of content including 38 maps and 197 data files. Server configuration names reveal a larger cluster design. Native account and matchmaking services are distinct from in-match Unreal networking. The title describes evidence of shared code, not a working server on the disc.[3]

**4. First launch** · 2026-09-07 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/the-client-runs-the-side-doors-dont/)

An April 2008 client identifies itself as build 35256 on Windows 11. A plain start can yield a black window. The character creator can use a local fallback, but the hub stalls; editor, check, dedicated and listen modes fail or lead to repair. A creator screen or updater is not a match. Test only a separate copy.[4]

**5. Launcher traffic** · 2026-09-07 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/what-the-client-says-first/)

The legacy launcher opens an old TLS connection immediately and also tries a separate web request. Even a local login address did not confine the whole launcher. Keep it out of the local arena path; do not assume a destination argument isolates a process.[5]

### Script and data recovery

**6. Package reader** · 2026-09-08 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/teaching-the-decompiler-fury/)

The 407/36 package variant required UELib changes for the header, export records, custom ID types and native names. Fourteen files yielded roughly 2,000 classes, with some incomplete default settings. This is a reading corpus, distinct from the eleven packages negotiated at play time.[6]

**7. Server dependencies** · 2026-09-08 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/the-server-is-in-there-switched-off/)

Server branches remain in compiled script but are inactive in the shipped build. Character placement and character data are different jobs. Startup relies on managers, timers, external services and a staged database load. James counted 142 game procedures and 29 editor-only procedures, not a runnable database.[7]

**8. Data that never shipped** · 2026-09-08 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/cracking-the-data-files/)

A schema-driven decoder consumed 197 client tables to the byte and matched names for 191. James identified 87 missing tables including 39 for effects, as well as omissions for PvE, bots and rewards. Even the ability record is shorter on the client. Descriptions and column definitions cannot establish combat values.[8]

### Design and first connection

**9. Replacement server** · 2026-09-08 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/opening-phase-3/)

Other revival projects relied on a surviving game server or incompatible networking. Public UDK and UT3 materials provided comparisons, not a drop-in backend. James chose a new C# server to reuse his existing package reader and target one small arena first.[9]

**10. First map load** · 2026-09-08 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/the-clients-first-word/)

The new service progressed from decoding saved greetings to receiving a live join for EL1_Mortem. Loading the map and continuing to receive heartbeats did not hand control to the player. This is the first important distinction between connection and play.[10]

**11. Object dependencies** · 2026-09-09 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/the-client-wont-talk-so-i-opened-it-up/)

The original service prepared a player before arrival. For the local prototype, the relevant objects were match state, player state, controller and body. References require their targets to exist. A simpler non-combat game class was proposed, but the retrospective says the working path kept the combat class.[11]

**12. Source boundaries** · 2026-09-10 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/the-answer-key-i-wont-open/)

Another revival provided encouragement but not the needed implementation. James rejected leaked engine code and an impractical single-person clean-room split. Possible authorized archives were not dependencies. The client and legitimate public materials remained the evidence base.[12]

### Package and object agreement

**13. Package agreement** · 2026-09-10 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/the-checksum-that-wasnt/)

The apparent checksum issue was a field-order error. The package-specific component followed the GUID; all eleven packages were finally acknowledged. That removed one barrier but still did not spawn a character. This package identifier is not an installer file digest.[13]

**14. Working method** · 2026-09-10 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/how-much-of-this-is-me/)

James describes using Claude and Codex under usage limits, correcting conflicting instructions and replacing short-lived ticket automation with a shared state note and one active writer. Human choices and observed tests determine whether a proposed explanation holds.[14]

**15. A real but insufficient fix** · 2026-09-11 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/the-off-by-sixteen/)

Stored indices and export positions for two engine classes differed by sixteen. A separate reader corroborated the discrepancy, yet correcting it did not fix the scene. Packet acknowledgments did not establish that the client constructed the requested objects.[15]

**16. Concrete classes** · 2026-09-11 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/ten-days-debugging-a-placeholder/)

Two provisional classes were abstract. The match and player records were already being built, but the controller and body were not. Using the arena’s concrete GOCombatPlayerController and GOCombatAvatar let all four objects be created. That test ended before visual confirmation.[16]

**17. Runtime field order** · 2026-09-11 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/it-was-reading-everything-backwards/)

The running client ordered fields within each class in reverse of the file-based reconstruction: 554 of 563 assignments disagreed. Multiple checks had shared the same assumption. A separate 45-second disconnect was explained by server silence, not the dialog that appeared nearby.[17]

### From a loading screen to movement

**18. Loading completes** · 2026-09-11 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/the-loading-screen-came-down/)

Keepalives kept the connection alive. Correct argument presence, possession, HUD setup and preload completion allowed the loading screen to clear. The result was a distant view of the lava arena with a warning, not yet an animated character.[18]

**19. Misleading warning** · 2026-09-11 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/the-banner-was-never-about-the-connection/)

The HUD’s connection warning compares local game time with the last server time. A gap over twenty seconds can trigger it even with live traffic. The missing client-ready notification was a distinct question. Do not diagnose either symptom from the banner alone.[19]

**20. Visible movement** · 2026-09-13 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/the-call-that-never-leaves/)

Sending unwanted rotation data had displaced other state. Correct class-specific data, appearance and a valid animation family got the model out of its reference pose. Pulling the camera back revealed an animated character with a placeholder name. James reports WASD movement in Mortem with an unchanged client.[20]

**21. What the successful run actually used** · 2026-09-14 · [Original post](https://jamerlybob.github.io/fury-devlog/posts/the-shortcut-was-already-running/)

The working session already used a direct local arena address. The author did not need the old launcher, account service or realm service for that demonstration. A separate creator-screen realm poll ran after map load; its minimal status response populated a list even though the chooser was skipped. That is not account or matchmaking support.[21]

## Three distinctions worth keeping

- Historical design decisions can be superseded. [D012](https://github.com/Jamerlybob/fury-server-re/blob/ecfe82a601aaca7c8fd5bd0268f12d02c2da653e/docs/decisions/D012-milestone-4-shortcut-route.md) records the proposed alternative game class. The retrospective explicitly distinguishes the experiment from the running server.[11] Check the actual defaults in [Program.cs](../vendor/fury-server-re/server/src/Fury.ArenaServer/Program.cs), not older post numbers.
- The decompiler corpus and the live script roster have different scopes.[6][13] The ordered roster is in [ScriptPackageSet.cs](../vendor/fury-server-re/server/src/Fury.Packages/ScriptPackageSet.cs). For a launcher, match client, level and scripts together. Do not rename earlier packages to force a match.
- The reported direct session is a useful interoperability target, not independent evidence for Linux.[21] Of 44 linked illustrations, 43 were retrievable. The first GIF in post 20 (`MortemButNoCharacter.gif`) returned HTTP 404. Its caption and the final character GIF were available.[20] No alternate file was counted as the missing image.

## Sources

[1] https://jamerlybob.github.io/fury-devlog/posts/why-im-reviving-a-dead-mmo
[2] https://jamerlybob.github.io/fury-devlog/posts/i-emailed-the-guy-who-made-fury
[3] https://jamerlybob.github.io/fury-devlog/posts/the-client-has-the-server-inside-it
[4] https://jamerlybob.github.io/fury-devlog/posts/the-client-runs-the-side-doors-dont
[5] https://jamerlybob.github.io/fury-devlog/posts/what-the-client-says-first
[6] https://jamerlybob.github.io/fury-devlog/posts/teaching-the-decompiler-fury
[7] https://jamerlybob.github.io/fury-devlog/posts/the-server-is-in-there-switched-off
[8] https://jamerlybob.github.io/fury-devlog/posts/cracking-the-data-files
[9] https://jamerlybob.github.io/fury-devlog/posts/opening-phase-3
[10] https://jamerlybob.github.io/fury-devlog/posts/the-clients-first-word
[11] https://jamerlybob.github.io/fury-devlog/posts/the-client-wont-talk-so-i-opened-it-up
[12] https://jamerlybob.github.io/fury-devlog/posts/the-answer-key-i-wont-open
[13] https://jamerlybob.github.io/fury-devlog/posts/the-checksum-that-wasnt
[14] https://jamerlybob.github.io/fury-devlog/posts/how-much-of-this-is-me
[15] https://jamerlybob.github.io/fury-devlog/posts/the-off-by-sixteen
[16] https://jamerlybob.github.io/fury-devlog/posts/ten-days-debugging-a-placeholder
[17] https://jamerlybob.github.io/fury-devlog/posts/it-was-reading-everything-backwards
[18] https://jamerlybob.github.io/fury-devlog/posts/the-loading-screen-came-down
[19] https://jamerlybob.github.io/fury-devlog/posts/the-banner-was-never-about-the-connection
[20] https://jamerlybob.github.io/fury-devlog/posts/the-call-that-never-leaves
[21] https://jamerlybob.github.io/fury-devlog/posts/the-shortcut-was-already-running
