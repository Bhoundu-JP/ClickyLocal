using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Speech.Synthesis;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ClickyLocal;

public sealed class Companion
{
    readonly Settings settings;
    readonly OverlayWindow overlay;
    readonly Action<string> status;
    readonly LocalVisionClient claude;
    readonly PcAgent agent;

    // Set by the notch: shows an Allow / Deny panel and returns the user's choice.
    public Func<string, Task<bool>> Confirm { get; set; } = _ => Task.FromResult(false);
    readonly SpeechSynthesizer tts = new();
    PiperTts? piper;
    bool busy;
    public bool IsBusy => busy;
    // Questions about where something is must reach the pointer (the cursor buddy), not a plain text fact.
    static readonly Regex LocateRx = new(@"\b(where|point|pointing|cursor|crosser|show me where|which one|locate)\b", RegexOptions.IgnoreCase);

    void DirectLog(string q, string source, string reply) => Log.Write(settings, $"q={q}\n  source={source} reply={reply}");

    // Answers a request that did not need the model.
    void Answer(string question, string source, string reply)
    {
        DirectLog(question, source, reply);
        status(reply);
        Exchange?.Invoke(question, reply);
        SpeakText(reply);
    }

    // A request from the phone: the reply is returned instead of spoken.
    public async Task<string> AskRemoteAsync(string question, Func<string, Task<bool>> confirm, string channel = "Telegram")
    {
        var remote = new RemoteContext { Confirm = confirm, Channel = channel };
        RemoteContext.Current = remote;
        if (busy) return "I'm in the middle of something on the PC. Ask me again in a moment.";
        await AskAsync(question);
        return remote.Reply.Length > 0 ? remote.Reply : remote.Status;
    }

    // Instant commands, mail and calendar. Returns false when the request needs the normal path.
    async Task<bool> HandleFastAsync(string question)
    {
        if (settings.InstantCommands)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var command = Instant.Match(question, PcAgent.FindInstalled);
            bool local = RemoteContext.Current == null;
            bool marking = command?.Action is "circle" or "highlight" or "point";
            if (command != null && Instant.Usable(command) && (settings.PcControl || command.Action is "time" or "date") && (local || !marking))
            {
                // Typed or spoken on the PC these run at once; from the phone, locking or opening apps still asks.
                var stop = Panic.Token;
                if (settings.DryRun && !marking && command.Action is not ("time" or "date"))
                {
                    Answer(question, "instant", $"Dry run is on. I would do: {command.Action.Replace('_', ' ')} {command.Name}".Trim() + ".");
                    return true;
                }
                if (RemoteContext.Current is { } r && command.Action is not ("time" or "date" or "volume_up" or "volume_down" or "volume_set" or "mute" or "unmute" or "play_pause" or "next" or "previous" or "brightness_set" or "brightness_up" or "brightness_down")
                    && !await r.Confirm($"{r.Channel} request: {command.Action.Replace('_', ' ')} {command.Name}?"))
                {
                    Answer(question, "instant", "Okay, I won't.");
                    return true;
                }
                // Keys and clicks that send, delete or close something ask first.
                var risky = settings.AskBeforeRisky && local ? await Task.Run(() => Instant.RiskQuestion(command)) : null;
                if (risky != null && !await Confirm(risky))
                {
                    Answer(question, "instant", "Okay, I won't.");
                    return true;
                }
                if (stop.IsCancellationRequested) return true;
                var done = marking ? await MarkAsync(command) : await Task.Run(() => Instant.Run(command, settings));
                if (settings.ActionLogEnabled) ActionLog.Add(RemoteContext.Current?.Channel.ToLowerInvariant() ?? "pc", "instant " + command.Action, command.Name, done);
                Answer(question, $"instant in {clock.ElapsedMilliseconds} ms", done);
                return true;
            }
        }
        if (settings.AppUsageEnabled && AppUsageRx.IsMatch(question)) { Answer(question, "app-usage", AppUsage.Describe(question)); return true; }
        if (settings.GmailEnabled || settings.CalendarEnabled)
        {
            try
            {
                var answer = await GoogleCommands.TryAsync(question, settings, prompt => claude.AskAsync(prompt, new List<Shot>()));
                if (answer != null)
                {
                    // Mail text joins the conversation only when the model in use is allowed to see it.
                    if (!settings.IsOnline || settings.OnlineMayReadMail) claude.AddHistory(question, answer);
                    Answer(question, "google", answer);
                    return true;
                }
            }
            catch (Exception ex) { Answer(question, "google", "I couldn't reach Google. " + ex.Message); return true; }
        }
        return false;
    }

    async Task<string> MarkAsync(Instant.Command command)
    {
        var target = await Desktop.FindAsync(command.Name);
        if (target == null) return $"I couldn't find {command.Name} on the screen.";
        if (command.Action == "point") await overlay.FlyToAsync(new() { (target.X, target.Y, target.Name) });
        else Desktop.Draw?.Invoke(command.Action, target.Area);
        return "Here is " + target.Name + ".";
    }

    static readonly Regex AppUsageRx = new(@"\b(what|which)\s+apps?\b.*\b(did i use|have i used)\b|\bapp usage\b|\bscreen time\b", RegexOptions.IgnoreCase);

    // Today's meetings for the daily briefing, when the model is allowed to see them.
    async Task<string> CalendarForBriefingAsync()
    {
        if (!settings.CalendarEnabled || !Google.Connected(settings) || (settings.IsOnline && !settings.OnlineMayReadMail)) return "";
        try { return "\n" + Calendar.Describe(await Calendar.DayAsync(settings, DateTime.Now), DateTime.Now); }
        catch (Exception ex) { Log.Write(settings, "briefing calendar: " + ex.Message); return ""; }
    }
    static readonly Regex PcInfoRx = new(@"\b(battery|charge|charging|disk space|storage|hard (disk|drive)|free space|how much (ram|memory|space)|ram|memory usage|cpu|processor|uptime|how long.*(on|running))\b", RegexOptions.IgnoreCase);

    // Plain facts about the PC are read straight from Windows, so they are instant and right on any AI engine.
    static string? PcFact(string q)
    {
        if (!PcInfoRx.IsMatch(q)) return null;
        var lines = SystemTools.PcInfo().Split(Environment.NewLine.ToCharArray(), StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
        string Find(string prefix) => lines.FirstOrDefault(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ?? "";
        var picked = new List<string>();
        if (Regex.IsMatch(q, "battery|charg", RegexOptions.IgnoreCase)) picked.Add(Find("Battery"));
        if (Regex.IsMatch(q, "disk|storage|drive|space", RegexOptions.IgnoreCase)) picked.AddRange(lines.Where(l => l.StartsWith("Drive ")));
        if (Regex.IsMatch(q, @"\bram\b|memory", RegexOptions.IgnoreCase)) picked.Add(Find("Memory"));
        if (Regex.IsMatch(q, "cpu|processor", RegexOptions.IgnoreCase)) picked.Add(Find("Processor"));
        if (Regex.IsMatch(q, "uptime|how long", RegexOptions.IgnoreCase)) picked.Add(Find("On for"));
        picked = picked.Where(p => p.Length > 0).ToList();
        return picked.Count == 0 ? null : string.Join(". ", picked).Replace(":" + (char)92, ":") + ".";
    }
    static readonly Regex ScreenIntentRx = new(@"\b(screen|this|that|these|those|see|look|looking|showing|shows|window|tab|page|reading|here|error|button|click|where|displayed|picture|image|photo|read|cursor|app)\b", RegexOptions.IgnoreCase);
    static readonly Regex FindRx = new(@"(find|locate|look for|search for|where is|where's|open|show|get)\b.*\b(files?|folders?|documents?|pdfs?|photos?|pictures?|videos?)\b|\b(file|folder) ?name\b|\bmy .+ (folder|file)\b", RegexOptions.IgnoreCase);
    static readonly HashSet<string> FindStop = new(StringComparer.OrdinalIgnoreCase)
    { "can","could","would","you","please","hey","hi","click","clicky","find","locate","search","for","look","where","is","where's","my","the","a","an","open","show","me","in","on","at","file","files","folder","folders","explorer","named","name","called","it","to","and","document","documents","pdf","photo","picture","video","get","of","from","i","want","need","that","this","there","with","windows" };

    static string FindQuery(string q)
    {
        var words = Regex.Split(q, "[^A-Za-z0-9_'-]+").Where(w => w.Length > 0 && !FindStop.Contains(w)).ToList();
        return string.Join(" ", words);
    }
    static readonly Regex OpenAppsRx = new("(which|what).*(apps?|windows?|programs?|applications?).*(open|running)|(apps?|windows?|programs?).*(open|running).*(now|currently|right now|desktop|screen|pc|computer)", RegexOptions.IgnoreCase);

    // Speech fragments such as "uh" or "$7000." are not requests; Whisper makes them from coughs, music and half words.
    static readonly string[] Fillers = { "uh", "um", "umm", "uhh", "hmm", "mm", "huh", "ah", "oh", "er", "eh", "hm", "mhm", "okay", "ok", "yeah", "yes", "no" };
    public static bool Noise(string text)
    {
        var t = (text ?? "").Trim().Trim('.', ',', '!', '?', '-', ' ').ToLowerInvariant();
        if (t.Length == 0) return true;
        int letters = 0; foreach (var ch in t) if (char.IsLetter(ch)) letters++;
        if (letters < 2) return true;                         // only digits or symbols
        return Array.IndexOf(Fillers, t) >= 0;
    }

    // Shows a line and says it aloud.
    // Says a line aloud without opening the panel.
    public void SpeakOnly(string text) => SpeakText(text);

    public void Announce(string text) { status(text); SpeakText(text); }

    // Uses the Windows voice for an utterance if Piper could not produce any audio, so Clicky is never silent.
    void Attach(PiperTts? p)
    {
        if (p != null) p.NoAudio += t => { try { tts.SpeakAsyncCancelAll(); tts.SpeakAsync(t); } catch { } };
        piper = p;
    }

    public void SetVoice(string name)
    {
        piper?.Stop();
        Attach(PiperTts.TryCreate(name));
    }

    void ApplyVoiceSettings()
    {
        if (piper == null) return;
        piper.LengthScale = 1.0 / Math.Max(0.5, settings.SpeechSpeed);
        piper.Volume = settings.Volume;
    }

    public void Preview(string text)
    {
        ApplyVoiceSettings();
        piper?.Speak(text);
    }

    public static string LogFile => LogPath;

    // Cuts off any speech in progress, for example when the user starts talking.
    public void StopSpeaking()
    {
        piper?.Stop();
        tts.SpeakAsyncCancelAll();
    }

    // Pauses or resumes whatever Clicky is saying. Returns true when speech is now paused.
    public bool TogglePause()
    {
        if (piper != null)
        {
            if (piper.Paused) piper.Resume(); else piper.Pause();
            return piper.Paused;
        }
        if (tts.State == SynthesizerState.Paused) { tts.Resume(); return false; }
        if (tts.State == SynthesizerState.Speaking) { tts.Pause(); return true; }
        return false;
    }

    public bool IsSpeaking => piper != null ? piper.Speaking : tts.State != SynthesizerState.Ready;

    public bool IsPaused => piper?.Paused ?? tts.State == SynthesizerState.Paused;

    public event Action<string, string>? Exchange;

    static readonly Regex MultiRx = new(@"\b(and|then|also|next|after that|followed by)\b|,", RegexOptions.IgnoreCase);

    // Strips markdown, emoji and symbols that a voice would read out loud.
    static string ForSpeech(string s)
    {
        s = Regex.Replace(s, @"[\uD800-\uDFFF]|[*_`#>~]+", "");
        s = s.Replace("&", " and ").Replace("Ctrl", "Control").Replace("+", " plus ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    static string Region(double fx, double fy)
    {
        string h = fx < 0.33 ? "left" : fx > 0.66 ? "right" : "center";
        string v = fy < 0.33 ? "top" : fy > 0.66 ? "bottom" : "middle";
        return v == "middle" && h == "center" ? "center" : $"{v} {h}";
    }

    static readonly string LogPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClickyLocal", "debug.log");

    public Companion(Settings s, OverlayWindow o, Action<string> statusCallback)
    {
        settings = s; overlay = o; claude = new LocalVisionClient(s);
        status = text => { if (RemoteContext.Current is { } r) r.Status = text; else statusCallback(text); };
        Exchange += (_, reply) => { if (RemoteContext.Current is { } r) r.Reply = reply; };
        Attach(PiperTts.TryCreate(s.Voice));
        agent = new PcAgent(s, claude);
        JobManager.Finished += OnJobFinished;
        Assistant.ReminderDue += OnReminderDue;
    }

    // Finds one named item: exact word match first, then the model choosing from the visible control names.
    async Task<UiLocator.Hit?> ResolveAsync(string phrase, List<UiLocator.Item> items, List<UiLocator.Item> cands)
    {
        var hit = UiLocator.Lexical(phrase, items);
        if (hit != null) return hit;
        int idx = await claude.PickAsync(phrase, cands.Select(c => c.Name).ToList());
        return idx > 0 && UiLocator.Plausible(phrase, cands[idx - 1].Name) ? UiLocator.ToHit(cands[idx - 1]) : null;
    }

    void SpeakText(string text)
    {
        if (!settings.Speak || text.Length == 0 || RemoteContext.Current != null) return;
        ApplyVoiceSettings();
        if (piper != null) piper.Speak(ForSpeech(text));
        else
        {
            tts.SpeakAsyncCancelAll();
            tts.SpeakAsync(ForSpeech(text));
        }
    }

    // Requests that ask Clicky to act on the PC go to the tool-using agent instead of the screen Q&A.
    async Task RunAgentAsync(string question, string? agentPrompt = null)
    {
        async Task<bool> AskPermission(string what)
        {
            if (RemoteContext.Current is { } r) return await r.Confirm(what);
            SpeakText("I need your okay for that.");
            return await Confirm(what);
        }

        var reply = await agent.RunAsync(agentPrompt ?? question, AskPermission, t => status(t));
        if (string.IsNullOrWhiteSpace(reply)) reply = "Done.";
        claude.AddHistory(question, reply);
        var (spoken, _) = LocalVisionClient.Parse(reply);
        status(spoken);
        Exchange?.Invoke(question, spoken);
        TraceLog.Record(settings, question, spoken, "agent");
        SpeakText(spoken);
        DirectLog(question, "agent", reply);
    }

    static readonly Regex RememberRx = new(@"^\s*(?:(?:hey|ok|okay)\s+clicky[,\s]+)?(?:please\s+)?(?:remember|don't forget|do not forget|make a note|note down|note)\s+(?:that\s+)?(.+?)[.!]?\s*$", RegexOptions.IgnoreCase);
    static readonly Regex ForgetRx = new(@"^\s*(?:(?:hey|ok|okay)\s+clicky[,\s]+)?(?:please\s+)?forget\s+(?:about\s+|that\s+)?(.+?)[.!]?\s*$", RegexOptions.IgnoreCase);

    // Turns "my name is Sam" into "the user's name is Sam" so it reads right when it is recalled later.
    static string ThirdPerson(string s)
    {
        s = Regex.Replace(s, @"\bI'm\b|\bI am\b", "the user is", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bmy\b", "the user's", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b(I|me)\b", "the user");
        return s;
    }

    // "Remember that ..." and "forget ..." are handled directly: instant, and they don't depend on the model getting it right.
    bool HandleMemoryCommand(string question)
    {
        if (!settings.MemoryEnabled) return false;
        string? reply = null;
        var m = RememberRx.Match(question);
        if (m.Success)
        {
            Extras.Remember(ThirdPerson(m.Groups[1].Value));
            reply = "Got it, I'll remember that.";
        }
        else if ((m = ForgetRx.Match(question)).Success)
            reply = Extras.Forget(m.Groups[1].Value) > 0 ? "Okay, I've forgotten that." : "I don't have anything like that saved.";
        if (reply == null) return false;
        status(reply);
        Exchange?.Invoke(question, reply);
        SpeakText(reply);
        DirectLog(question, "memory", reply);
        return true;
    }

    // ---------- background jobs and routines, by voice ----------

    const RegexOptions I = RegexOptions.IgnoreCase;
    const string Lead = @"^\s*(?:(?:hey|ok|okay)\s+clicky[,\s]+)?(?:(?:please|can you|could you|would you)\s+)*";
    static readonly Regex ResearchRx = new(Lead + @"(?:research|investigate|look into|do (?:some )?research (?:on|about))\s+(.+?)(?:\s+in the background)?[.!?]?\s*$", I);
    static readonly Regex BackgroundRx = new(Lead + @"(.+?)\s+in the background[.!?]?\s*$", I);
    static readonly Regex JobListRx = new(Lead + @"(?:(?:list|show|what are)\s+(?:me\s+)?(?:my\s+|the\s+)?(?:background\s+)?(?:jobs|tasks|research)|what\s+(?:jobs|tasks)\s+are\s+(?:running|going)|what(?:'s| is)\s+running|how(?:'s| is)\s+(?:the|my)\s+(?:research|job))\b.*$", I);
    static readonly Regex JobCancelRx = new(Lead + @"(?:cancel|stop)\s+(?:the\s+|my\s+)?(?:background\s+)?(?:job|research|task)(?:\s+(?:on|about|for)\s+(.+?))?[.!?]?\s*$", I);
    static readonly Regex JobResultRx = new(Lead + @"(?:show|open|read|give|get)\s+(?:me\s+)?(?:the\s+)?(?:(?:latest|last|finished)\s+)?(?:job\s+|research\s+)?(?:results?|report|findings)(?:\s+(?:on|about|for|of)\s+(.+?))?[.!?]?\s*$", I);
    static readonly Regex RoutineListRx = new(Lead + @"(?:list|show|what are)\s+(?:me\s+)?(?:my\s+|the\s+)?(?:routines|schedules|scheduled (?:jobs|tasks)|repeating (?:jobs|tasks))\b.*$", I);
    static readonly Regex RoutineStopRx = new(Lead + @"(?:stop|cancel|delete|remove)\s+(?:the\s+|my\s+)?(?:routine\s+(.+?)|(.+?)\s+routine)[.!?]?\s*$", I);
    static readonly Regex EveryRx = new(@"\b(?:every|each)\s+((?:day|morning|evening|night|weekdays?|weekends?|hour|\d+\s*(?:minutes?|mins?|hours?|hrs?)|(?:mon|tues|wednes|thurs|fri|satur|sun)days?)(?:\s+(?:at|around)\s+\d{1,2}(?::\d{2})?\s*(?:am|pm)?)?)", I);
    static readonly Regex TaskVerbRx = new(@"\b(research|check|look up|find out|summari[sz]e|tell me|get me|give me|read|news|update me|report on|keep me)\b", I);

    static string ShortTitle(string text)
    {
        var words = Regex.Replace(text.Trim(), @"\s+", " ").Split(' ').Take(7);
        var t = string.Join(" ", words).TrimEnd('.', ',', '!', '?');
        return t.Length > 0 ? char.ToUpper(t[0]) + t[1..] : "Job";
    }

    string StartJob(string title, string prompt, string spoken)
    {
        JobManager.Start(settings, title, prompt);
        return spoken;
    }

    // Returns a reply when the request is about jobs or routines, otherwise null so normal handling continues.
    string? HandleJobCommand(string q)
    {
        Match m;
        if ((m = JobCancelRx.Match(q)).Success)
        {
            var job = JobManager.Find(m.Groups[1].Value, true);
            return job != null && JobManager.Cancel(job) ? $"Okay, I cancelled {job.Title}." : "There's no running job to cancel.";
        }
        if (JobListRx.IsMatch(q))
        {
            var all = JobManager.AllJobs();
            var running = all.Where(j => j.Status == "running").ToList();
            if (running.Count > 0) return $"I'm working on {running.Count} job{(running.Count > 1 ? "s" : "")}: " + string.Join(", ", running.Select(j => j.Title)) + ".";
            var last = all.FirstOrDefault();
            return last == null ? "I haven't run any background jobs yet." : $"Nothing is running. The last one was {last.Title}, and it {(last.Status == "done" ? "finished" : last.Status)}.";
        }
        if ((m = JobResultRx.Match(q)).Success)
        {
            var job = JobManager.Find(m.Groups[1].Value) is { Status: "done" } f ? f : JobManager.AllJobs().FirstOrDefault(j => j.Status == "done");
            if (job == null) return "I don't have a finished job to show yet.";
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(job.ArtifactPath) { UseShellExecute = true }); } catch { }
            return $"Here's the report on {job.Title}. {JobManager.Summary(job)}";
        }
        if (RoutineListRx.IsMatch(q))
        {
            var rs = JobManager.AllRoutines();
            return rs.Count == 0 ? "You don't have any routines yet." : "You have " + string.Join("; ", rs.Select(r => $"{r.Title}, {r.When}{(r.Enabled ? "" : " (paused)")}")) + ".";
        }
        if ((m = RoutineStopRx.Match(q)).Success)
        {
            var r = JobManager.FindRoutine(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
            return r != null && JobManager.RemoveRoutine(r) ? $"Okay, I stopped the {r.Title} routine." : "I couldn't find that routine.";
        }

        var every = EveryRx.Match(q);
        if (every.Success && TaskVerbRx.IsMatch(q) && !Regex.IsMatch(q, @"^\s*(what|how|why|when|does|is|are)\b", I))
        {
            var schedule = new Routine();
            if (JobManager.TryParseWhen(every.Groups[1].Value, schedule))
            {
                var task = EveryRx.Replace(q, " ");
                task = Regex.Replace(task, @"^\s*(?:(?:hey|ok|okay)\s+clicky[,\s]+)?(?:(?:please|can you|could you)\s+)*(?:set up|schedule|create|make)?\s*(?:a\s+)?(?:routine|repeating job)?\s*(?:to|that)?\s*", "", I);
                task = Regex.Replace(task, @"\s+", " ").Trim(' ', ',', '.', '!', '?');
                if (task.Length > 3)
                {
                    var r = JobManager.AddRoutine(ShortTitle(task), task, schedule);
                    return $"Done. I'll do that {r.When}, while Clicky is open and your PC is awake.";
                }
            }
        }

        if ((m = ResearchRx.Match(q)).Success)
            return StartJob("Research: " + ShortTitle(m.Groups[1].Value), "Research this topic and write a report: " + m.Groups[1].Value.Trim(),
                $"On it. I'll research {m.Groups[1].Value.Trim()} in the background and tell you when it's ready.");
        if ((m = BackgroundRx.Match(q)).Success && m.Groups[1].Value.Trim().Length > 3)
            return StartJob(ShortTitle(m.Groups[1].Value), m.Groups[1].Value.Trim(), "Okay, I'll work on that in the background and tell you when it's done.");
        return null;
    }

    // ---------- assistant: to-do list, reminders, briefing, standing preferences ----------

    static readonly Regex RemindRx = new(Lead + @"remind me\b", I);
    static readonly Regex ReminderListRx = new(Lead + @"(?:what|which)\s+reminders\b.*|" + Lead + @"(?:list|show|read)\s+(?:me\s+)?(?:my\s+|the\s+)?reminders\b.*", I);
    static readonly Regex ReminderCancelRx = new(Lead + @"(?:cancel|delete|remove|forget)\s+(?:the\s+|my\s+)?reminder(?:\s+(?:about|to|for)\s+(.+?))?[.!?]?\s*$", I);
    static readonly Regex TodoAddRx1 = new(Lead + @"(?:add|put)\s+(.+?)\s+(?:to|on|onto)\s+(?:my\s+)?(?:to-?do|task)s?\s*(?:list)?[.!?]?\s*$", I);
    static readonly Regex TodoAddRx2 = new(Lead + @"(?:add\s+(?:a\s+)?(?:new\s+)?(?:task|to-?do)|new task|new to-?do)\s*[:,-]?\s*(.+?)[.!?]?\s*$", I);
    static readonly Regex TodoListRx = new(Lead + @"(?:what(?:'s| is)\s+on\s+my\s+(?:to-?do|task)s?\s*(?:list)?|(?:list|show|read)\s+(?:me\s+)?(?:my\s+)?(?:tasks|to-?dos?|to-?do list|task list)|what do i (?:have|need) to do)\b.*", I);
    static readonly Regex TodoDoneRx = new(Lead + @"(?:mark\s+(.+?)\s+(?:as\s+)?(?:done|complete(?:d)?)|i(?:'ve| have)?\s+(?:finished|completed|done)\s+(.+?)|(?:tick off|check off|cross off)\s+(.+?)|done with\s+(.+?))[.!?]?\s*$", I);
    static readonly Regex TodoRemoveRx = new(Lead + @"(?:remove|delete)\s+(.+?)\s+from\s+my\s+(?:to-?do|task)s?\s*(?:list)?[.!?]?\s*$", I);
    static readonly Regex PreferenceRx = new(Lead + @"(?:from now on|going forward)[,\s]+(.+?)[.!?]?\s*$", I);
    static readonly Regex BriefingRx = new(Lead + @"(?:give me (?:my |a |the )?(?:daily |morning )?(?:briefing|brief)|brief me|(?:good )?morning,? clicky|what(?:'s| does) my day (?:look|like)|plan my day)\b.*", I);

    string? HandleAssistantCommand(string q, out string? agentPrompt)
    {
        agentPrompt = null;
        Match m;
        var now = DateTime.Now;

        if (BriefingRx.IsMatch(q)) { agentPrompt = Assistant.BriefingPrompt(now); return null; }

        if (RemindRx.IsMatch(q))
        {
            var parsed = Assistant.ParseReminder(q, now);
            if (parsed == null) return "When should I remind you? Say it with a time, like in twenty minutes, or at five p m.";
            var (text, at) = parsed.Value;
            Assistant.AddReminder(text, at);
            return $"Okay, I'll remind you to {text} {Assistant.FriendlyTime(at, now)}.";
        }
        if (ReminderListRx.IsMatch(q))
        {
            var rs = Assistant.Reminders();
            return rs.Count == 0 ? "You don't have any reminders set." : "Your reminders: " + string.Join("; ", rs.Take(6).Select(r => $"{r.Text}, {Assistant.FriendlyTime(r.At, now)}")) + ".";
        }
        if ((m = ReminderCancelRx.Match(q)).Success)
        {
            var r = Assistant.CancelReminder(m.Groups[1].Value);
            return r != null ? $"Okay, I cancelled the reminder to {r.Text}." : "I couldn't find that reminder.";
        }

        if (TodoListRx.IsMatch(q)) return Assistant.DescribeTodos();
        if ((m = TodoRemoveRx.Match(q)).Success)
        {
            var t = Assistant.RemoveTodo(m.Groups[1].Value);
            return t != null ? $"Removed {t.Text} from your list." : "I couldn't find that on your list.";
        }
        if ((m = TodoAddRx1.Match(q)).Success || (m = TodoAddRx2.Match(q)).Success)
        {
            var t = Assistant.AddTodo(m.Groups[1].Value);
            return $"Added {t.Text} to your to-do list.";
        }
        if ((m = TodoDoneRx.Match(q)).Success)
        {
            var target = string.Join(" ", m.Groups.Cast<Group>().Skip(1).Where(g => g.Success).Select(g => g.Value));
            var t = Assistant.CompleteTodo(target);
            if (t != null) return $"Nice, I ticked off {t.Text}.";
            // Not a to-do: "I finished the report" is just conversation, so let it through.
            if (!Regex.IsMatch(q, @"^\s*mark\b", I)) return null;
            return "I couldn't find that on your list.";
        }

        // "From now on, keep answers short" becomes a standing preference that is remembered.
        if (settings.MemoryEnabled && (m = PreferenceRx.Match(q)).Success)
        {
            Extras.Remember("Standing preference: " + ThirdPerson(m.Groups[1].Value));
            return "Got it, I'll do that from now on.";
        }
        return null;
    }

    void OnReminderDue(Reminder r)
    {
        var text = $"Reminder: {r.Text}";
        _ = TelegramBot.Send(text);
        _ = DiscordBot.Send(text);
        status(text);
        Exchange?.Invoke("Reminder", text);
        SpeakText($"Reminder: {r.Text}");
    }

    void OnJobFinished(Job job)
    {
        string text = job.Status == "done"
            ? $"Your job \"{job.Title}\" is ready. {JobManager.Summary(job)} Say \"show the results\" to open the full report."
            : $"The job \"{job.Title}\" didn't finish: {job.Progress}";
        status(text);
        Exchange?.Invoke("Background job: " + job.Title, text);
        if (!busy) SpeakText(job.Status == "done" ? $"Your job {job.Title} is ready." : $"The job {job.Title} didn't finish.");
    }

    // "That was a good answer" / "that was wrong" rate the last answer; good ones become training data.
    static readonly Regex GoodRx = new(@"^\s*(?:(?:hey|ok|okay)\s+clicky[,\s]+)?(?:good answer|great answer|nice answer|thumbs up|that was (?:good|great|right|correct|perfect|helpful)|that's (?:right|correct|perfect|great))[.!]?\s*$", RegexOptions.IgnoreCase);
    static readonly Regex BadRx = new(@"^\s*(?:(?:hey|ok|okay)\s+clicky[,\s]+)?(?:bad answer|wrong answer|thumbs down|that was (?:bad|wrong|incorrect|not right|not helpful)|that's (?:wrong|incorrect|not right))[.!]?\s*$", RegexOptions.IgnoreCase);

    bool HandleFeedback(string question)
    {
        double score;
        if (GoodRx.IsMatch(question)) score = 1.0;
        else if (BadRx.IsMatch(question)) score = 0.0;
        else return false;
        string reply;
        if (!settings.LearnFromChats) reply = "Learning from chats is switched off in settings.";
        else if (!TraceLog.Rate(score)) reply = "I have no recent answer to rate yet.";
        else reply = score >= 0.5 ? "Thanks, noted. I'll learn from that one." : "Noted. I'll keep that one out of my training.";
        status(reply);
        Exchange?.Invoke(question, reply);
        SpeakText(reply);
        return true;
    }

    public async Task AskAsync(string question)
    {
        if (Noise(question)) { status("I didn't catch that. Say it again?"); return; }
        if (HandleFeedback(question)) return;
        if (await HandleFastAsync(question)) return;
        if (!LocateRx.IsMatch(question) && PcFact(question) is { } fact) { DirectLog(question, "pc-fact", fact); status(fact); Exchange?.Invoke(question, fact); SpeakText(fact); return; }
        // "Find the Bennett folder" is done directly: search the PC, open File Explorer on the match.
        if (FindRx.IsMatch(question) && FindQuery(question).Length >= 2)
        {
            var fq = FindQuery(question);
            status("Looking for " + fq + "...");
            var hits = await Task.Run(() => FileFinder.Search(fq, null, s => s));
            string fr;
            if (hits.Count == 0) fr = "I searched your folders and drives but found nothing called " + fq + ".";
            else
            {
                var best = hits[0];
                FileFinder.ShowInExplorer(best);
                bool openIt = !settings.DryRun && question.Contains("open", StringComparison.OrdinalIgnoreCase) && System.IO.File.Exists(best) && !question.Contains("explorer", StringComparison.OrdinalIgnoreCase);
                // Opening a file can run a program, so a request from the phone has to be approved.
                if (openIt && RemoteContext.Current is { } remote) openIt = await remote.Confirm(remote.Channel + " request: open this file?\n" + best);
                if (openIt) { try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(best) { UseShellExecute = true }); } catch { } }
                fr = "Found " + System.IO.Path.GetFileName(best) + " in " + System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(best) ?? "") + ". I opened File Explorer on it." + (hits.Count > 1 ? " There are " + (hits.Count - 1) + " other matches." : "");
            }
            DirectLog(question, "find-file", fr); status(fr); Exchange?.Invoke(question, fr); SpeakText(fr); return;
        }
        // "Which apps are open?" is answered straight from Windows, so it is instant and always correct.
        if (OpenAppsRx.IsMatch(question))
        {
            var openApps = WindowInfo.SpokenOpenApps();
            if (openApps.Length > 0) { DirectLog(question, "open-apps", openApps); status(openApps); Exchange?.Invoke(question, openApps); SpeakText(openApps); return; }
        }
        if (busy || string.IsNullOrWhiteSpace(question)) return;
        busy = true;
        try
        {
            status($"Heard: \"{question}\" - thinking...");
            if (HandleMemoryCommand(question)) return;
            if (HandleAssistantCommand(question, out var briefing) is { } assistReply)
            {
                status(assistReply);
                Exchange?.Invoke(question, assistReply);
                SpeakText(assistReply);
                return;
            }
            if (briefing != null) { await RunAgentAsync(question, briefing + await CalendarForBriefingAsync()); return; }
            if (HandleJobCommand(question) is { } jobReply)
            {
                status(jobReply);
                Exchange?.Invoke(question, jobReply);
                SpeakText(jobReply);
                return;
            }
            if ((settings.PcControl && !LocateRx.IsMatch(question) && PcAgent.LooksLikeAction(question)) || Extras.WantsPlugin(settings, question))
            {
                await RunAgentAsync(question);
                return;
            }
            bool wantsLocation = UiLocator.HasIntent(question);
            var shotsTask = Task.Run(() => ScreenGrab.CaptureAll(settings.AllScreens, settings));
            var itemsTask = Task.Run(() => wantsLocation ? UiLocator.Collect() : new List<UiLocator.Item>());
            var shots = await shotsTask;
            var items = await itemsTask;
            var focus = shots.FirstOrDefault(s => s.HasCursor) ?? shots[0];

            var targets = new List<(double x, double y, string label)>();
            string? hint = null;
            string source = wantsLocation ? "none" : "no-location-intent";
            var phrases = new List<string>();

            if (wantsLocation && items.Count >= 5)
            {
                var locQ = UiLocator.StripLandmarks(question);
                phrases = MultiRx.IsMatch(locQ) ? await claude.ExtractTargetsAsync(locQ) : new List<string> { locQ };
                if (phrases.Count == 0) phrases.Add(locQ);

                var cands = UiLocator.Candidates(items);
                var found = new List<string>();
                var missed = new List<string>();
                foreach (var phrase in phrases)
                {
                    var hit = await ResolveAsync(phrase, items, cands);
                    if (hit == null) { missed.Add(phrase); continue; }
                    if (targets.Any(t => t.label == hit.Name)) continue;
                    var sh = shots.FirstOrDefault(s => s.Bounds.Contains((int)hit.X, (int)hit.Y)) ?? focus;
                    double fx = (hit.X - sh.Bounds.X) / sh.Bounds.Width, fy = (hit.Y - sh.Bounds.Y) / sh.Bounds.Height;
                    targets.Add((hit.X, hit.Y, hit.Name));
                    found.Add($"\"{hit.Name}\" (what they called \"{phrase}\") is in the {Region(fx, fy)} part of the screen");
                }

                source = $"ui targets={phrases.Count} found={found.Count}";
                var parts = new List<string>();
                if (found.Count > 0) parts.Add("You can see that " + string.Join("; ", found) + ". Tell them where, casually and in the order they asked, like a friend pointing it out.");
                if (missed.Count > 0) parts.Add("You looked but couldn't spot " + string.Join(", ", missed.Select(m => $"\"{m}\"")) + " on their screen. Say so in a relaxed way instead of guessing where it is.");
                hint = string.Join(" ", parts);
            }
            else if (wantsLocation)
            {
                // App without accessible controls (for example Blender): fall back to the vision model, which is approximate.
                var f = await claude.LocateAsync(question, focus);
                source = "vision";
                if (f is { } v)
                {
                    double scale = (double)focus.Bounds.Width / focus.ImgW;
                    targets.Add((focus.Bounds.X + v.x * scale, focus.Bounds.Y + v.y * scale, ""));
                    hint = $"What they asked about looks like it's somewhere in the {Region(v.x / focus.ImgW, v.y / focus.ImgH)} part of the screen, but you're not completely sure. Say that casually.";
                }
            }

            // When the position is already known exactly, answer from the note alone; screenshots only distract a small model.
            // The reply streams in: each finished sentence is spoken and shown right away instead of after the whole answer.
            if (RemoteContext.Current == null) StopSpeaking();
            ApplyVoiceSettings();
            var stop = Panic.Token;
            var shownSoFar = new System.Text.StringBuilder();
            void OnSentence(string sentence)
            {
                var (clean, _) = LocalVisionClient.Parse(sentence);
                if (clean.Length == 0 || stop.IsCancellationRequested) return;
                shownSoFar.Append(shownSoFar.Length > 0 ? " " : "").Append(clean);
                status(shownSoFar.ToString());
                if (!settings.Speak || RemoteContext.Current != null) return;
                if (piper != null) piper.SpeakQueued(ForSpeech(clean));
                else tts.SpeakAsync(ForSpeech(clean));
            }
            // The small built-in model gets confused by a screenshot nobody asked about, so it only sees one when the question is about the screen.
            bool skipShots = source.StartsWith("ui") || (settings.IsBuiltin && !ScreenIntentRx.IsMatch(question));
            var reply = await claude.AskAsync(question, skipShots ? new List<Shot>() : shots, hint, OnSentence);
            stop.ThrowIfCancellationRequested();
            var (spoken, _) = LocalVisionClient.Parse(reply);
            bool gotAnswer = !string.IsNullOrWhiteSpace(spoken);
            if (!gotAnswer) spoken = settings.IsOnline ? "The online AI model sent back nothing (it may be busy or rate-limited). Try again, or switch to Local AI from the engine menu." : "The AI sent back nothing. Please try again.";
            status(settings.RouterEnabled ? spoken + "\n(answered by " + ModelGateway.LastProvider + ")" : spoken);
            Exchange?.Invoke(question, spoken);
            if (gotAnswer) TraceLog.Record(settings, question, spoken, "screen");

            Log.Write(settings, $"q={question}\n  source={source} by={ModelGateway.LastProvider} phrases=[{string.Join(" | ", phrases)}] items={items.Count}\n  reply={reply}\n  targets=[{string.Join("; ", targets.Select(t => $"({t.x:0},{t.y:0}) {t.label}"))}]");
            if (targets.Count > 0 && RemoteContext.Current == null) await overlay.FlyToAsync(targets);
        }
        catch (OperationCanceledException) { status("Stopped."); }
        catch (Exception ex) { status("Error: " + ex.Message); }
        finally { busy = false; }
    }
}
