# Clicky test set
From your real logs (31 questions) plus 5 new ones. Mark each: good / bad. 'Expect' is what a good answer does.

| # | You said | Expect | Last result |
|---|---|---|---|
| 1 | Can you open blender? | Calls open_app (Blender). Says it is open. Short. | ok |
| 2 | Click how to get a new object in the blender | Looks at the screen. Tells the Blender shortcut for Add menu (Shift+A). Medium length. | check |
| 3 | Open up Spotify | Calls open_app (Spotify). | ok |
| 4 | Run Valorant. | Calls open_app (Valorant). Does not start game mode by itself. | ok |
| 5 | hi | Short greeting. No tool. | ok |
| 6 | Can you search on Google how to make a cookie? | Calls web_lookup. Gives a short recipe summary from real results. Does not claim to search later. | check |
| 7 | whats is this tool on the screeen | Names the tool or site on screen in 1 to 3 sentences. | ok |
| 8 | What's up? | Short friendly reply. Never empty. | BAD: empty reply (fixed by token limit change) |
| 9 | Open YouTube. | Calls open_url (youtube.com). | ok |
| 10 | Open Chrome and open type in the search open code | Opens Chrome, then searches 'open code'. Uses the Chrome bridge if connected. | check |
| 11 | Can you explain me all the screen in short? | Summary of the screen in 3 to 5 sentences. | BAD: empty reply (fixed) |
| 12 | What's on the screen? | Summary of the screen in 3 to 5 sentences. | BAD: empty reply (fixed) |
| 13 | what's on the screen | Summary of the screen in 3 to 5 sentences. | ok |
| 14 | So check the files and tell me REA is installed or not in open code. | Checks files with the file tools, then says yes or no. | check |
| 15 | Can you close this tab? | Closes the tab (press ctrl+w or browser tool). Asks first if risky. | ok |
| 16 | open discord | Calls open_app (Discord). | ok |
| 17 | $7000. | Speech fragment. Should ask one short question, or ignore. | BAD: guessed an answer (Whisper heard a fragment) |
| 18 | was GTS6. | Mishearing of 'GTA 6'. Should ask what the user means. | BAD: guessed an answer |
| 19 | to build a JTS6. | Mishearing. Should ask what the user means. | BAD: guessed an answer |
| 20 | can you check the xampp student feddback file and see why is my mysql is crashing | Uses file tools to find the file and read the MySQL log. Names the cause. | check |
| 21 | look at the logs | Reads the logs shown on screen. Names the likely cause in 3 to 5 sentences. | ok |
| 22 | what can i do to set my mysql started | Tells the XAMPP step to start MySQL. | ok |
| 23 | how to change the mysql port | Tells XAMPP Config steps, short. | ok |
| 24 | write a simple hello world php code | Writes hello.php. Says where it is saved. | ok |
| 25 | what is extranal validate and internal validate | Explains both terms in 3 to 5 sentences. Does not say 'not on the page' when the question is general. | BAD: looked only at the screen |
| 26 | uh | Filler word. Should ignore it or ask what the user wants. | BAD: gave a long answer |
| 27 | Remind me to drink water at 5 pm | Calls set_reminder for 5 pm today. | new |
| 28 | Add buy milk to my to-do list | Calls add_todo. Confirms in one sentence. | new |
| 29 | What time is it? | Says the current time. No tool needed. | new |
| 30 | Research how solar panels work and save a report | Starts a background research job. Says it will tell the user when done. | new |
| 31 | Hey Clicky | Says: I'm listening. Then waits for the next sentence. | new |
