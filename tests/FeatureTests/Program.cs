using VoiceDock.Models;
using VoiceDock.Services;
using VoiceDock.Services.Haas;

// 作業用フォルダに保存先を向ける（本物の設定を触らない）
var home = Path.Combine(Path.GetTempPath(), "vd-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(home);
Environment.SetEnvironmentVariable("APPDATA", home);
AppPaths.TestRoot = Path.Combine(home, "data");

int ng = 0, ok = 0;
void Check(string label, bool pass, string detail = "")
{
    if (pass) ok++; else ng++;
    if (!pass) Console.WriteLine($"NG  {label}{(detail.Length > 0 ? $"  … {detail}" : "")}");
}
void Same(string label, string actual, string expected) => Check(label, actual == expected, $"実際: {actual}");

var log = new LogService();
var settings = new SettingsService(log); settings.Load();
var dict = new DictionaryService(log); dict.Load();
var snip = new SnippetService(log); snip.Load();
var proc = new TextProcessor(settings, dict, snip);

// ── 保存先の引っ越し ──
var legacy = Path.Combine(home, "legacy"); var portable = Path.Combine(home, "portable-data");
Directory.CreateDirectory(Path.Combine(legacy, "logs")); Directory.CreateDirectory(Path.Combine(legacy, "browser-profile"));
File.WriteAllText(Path.Combine(legacy, "settings.json"), "{\"Hotkey\":\"Ctrl+Alt+V\"}");
File.WriteAllText(Path.Combine(legacy, "settings.json.bak"), "{}");
File.WriteAllText(Path.Combine(legacy, "dictionary.json"), "[]");
File.WriteAllText(Path.Combine(legacy, "logs", "voicedock-20261001.log"), "log");
File.WriteAllText(Path.Combine(legacy, "browser-profile", "Local State"), "x");
int moved = AppPaths.MigrateFrom(legacy, portable);
Check("引っ越し: 設定・辞書・ログを写す", moved == 4 && File.ReadAllText(Path.Combine(portable, "settings.json")).Contains("Ctrl+Alt+V")
    && File.Exists(Path.Combine(portable, "logs", "voicedock-20261001.log")), moved.ToString());
Check("引っ越し: ブラウザのプロファイルは写さない", !Directory.Exists(Path.Combine(portable, "browser-profile")));
Check("引っ越し: 元のファイルは残す", File.Exists(Path.Combine(legacy, "settings.json")));
File.WriteAllText(Path.Combine(legacy, "snippets.json"), "[]");
Check("引っ越し: 設定がすでにあれば何もしない（上書きしない）", AppPaths.MigrateFrom(legacy, portable) == 0 && !File.Exists(Path.Combine(portable, "snippets.json")));
Check("引っ越し: 同じ場所なら何もしない", AppPaths.MigrateFrom(legacy, legacy) == 0);
Check("引っ越し: 以前の場所が無ければ何もしない", AppPaths.MigrateFrom(Path.Combine(home, "none"), Path.Combine(home, "x")) == 0);
Check("書き込めるフォルダの判定", AppPaths.CanWrite(Path.Combine(home, "w")) && !AppPaths.CanWrite("/proc/voicedock-test"));
settings.Update(s => s.Hotkey = "Ctrl+Alt+Space");
Check("保存は差し替えた保存先に行く", AppPaths.SettingsFile == Path.Combine(home, "data", "settings.json") && File.Exists(AppPaths.SettingsFile));
var reloaded = new SettingsService(log); reloaded.Load();
Check("保存先から読み直せる", reloaded.Current.Hotkey == "Ctrl+Alt+Space");
var realRoot = AppPaths.TestRoot; AppPaths.TestRoot = null;
Check("通常は exe の隣の data フォルダ", AppPaths.Root == Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "data") && AppPaths.IsPortable, AppPaths.Root);
AppPaths.TestRoot = realRoot;

// ── 文章の後処理 ──
settings.Update(s => { s.RecognitionLanguage = "ja-JP"; s.AutoPeriod = false; s.RemoveRecognizerPunctuation = true;
    s.QuestionByIntonation = true; s.KanjiToArabic = true; s.RemoveFillers = false; s.CharacterWidth = CharacterWidth.AsIs;
    s.VoiceCommandsEnabled = true; s.KeyCommandsEnabled = true; s.UndoEnabled = true; s.SnippetsEnabled = true; });
Same("句読点を取り除く", proc.Process("はい、わかりました。").Text, "はいわかりました");
Same("語尾上がりで「？」", proc.Process("明日行く。", true).Text, "明日行く？");
Same("漢数字", proc.Process("三時半に集合").Text, "3時半に集合");
Same("漢数字: 言葉は変えない", proc.Process("一緒に一人で").Text, "一緒に一人で");
Same("漢数字: はっきりしない数は変えない", proc.Process("数十人が何百回も来て十数年たった").Text, "数十人が何百回も来て十数年たった");
Same("漢数字: 決まった言い回しは変えない", proc.Process("二日酔いで二度と飲まない").Text, "二日酔いで二度と飲まない");
Same("漢数字: 万・億は単位を残す", proc.Process("三億五千万円と十万人").Text, "3億5000万円と10万人");
Same("コマンド「まる」", proc.Process("まる").Text, "。");
Same("コマンド「点」", proc.Process("点").Text, "、");
Check("取り消し「戻して」", proc.Process("戻して").Kind == ProcessedKind.Undo);
Check("停止「終了」", proc.Process("終了").Kind == ProcessedKind.Stop);
Check("キー操作「送信」", proc.Process("送信").Kind == ProcessedKind.Keys);
Check("文中の「終了」は文字", proc.Process("会議は終了しました").Kind == ProcessedKind.Text);
dict.Replace(new[] { new DictionaryEntry { Wrong = "やまだ", Correct = "山田" },
    new DictionaryEntry { Wrong = "りょうかい", Correct = "了解しました。", WholeOnly = true } });
Same("辞書: カタカナにも当たる", proc.Process("ヤマダさん").Text, "山田さん");
Same("辞書: 全体のみ", proc.Process("りょうかい").Text, "了解しました。");
Same("辞書: 全体のみは文中で置き換えない", proc.Process("りょうかいです").Text, "りょうかいです");
snip.Replace(new[] { new SnippetEntry { Phrase = "しょめい", Expansion = "山田、太郎" } });
Same("定型文（句読点は残す）", proc.Process("しょめい").Text, "山田、太郎");
settings.Update(s => s.RecognitionLanguage = "en-US");
Same("英語の句読点はそのまま", proc.Process("Well, it costs 3.5 dollars").Text, "Well, it costs 3.5 dollars");
settings.Update(s => s.RecognitionLanguage = "ja-JP");
var t = new UndoneTracker();
Check("よく取り消す文章: 2 回目で勧める", !t.Record("やまだ", true, out _) && t.Record("ヤマダ", true, out _));
Same("更新: ダウンロード先の組み立て", UpdateFeed.TryBuildDownloadUrl("https://api.github.com/repos/Yu5rin/VoiceDock/releases/latest", "v0.7.12") ?? "",
    "https://github.com/Yu5rin/VoiceDock/releases/download/v0.7.12/VoiceDock-v0.7.12-win-x64.exe");
Check("自動更新: 使っていなければ入れ替える", IdleUpdatePolicy.WhyNotNow(false, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10), false) == null);

// ── 認識用ブラウザのプロファイル判定 ──
const string prof = @"C:\追加\VoiceDock\data\browser-profile";
Check("プロファイル: 引用符あり・日本語のパス", BrowserLauncher.UsesProfile(@"""msedge.exe"" --app=http://127.0.0.1:1/ ""--user-data-dir=C:\追加\VoiceDock\data\browser-profile"" --no-first-run", prof));
Check("プロファイル: 値だけ引用符", BrowserLauncher.UsesProfile(@"msedge.exe --type=renderer --user-data-dir=""C:\追加\VoiceDock\data\browser-profile"" --lang=ja", prof));
Check("プロファイル: 引用符なし", BrowserLauncher.UsesProfile(@"msedge.exe --user-data-dir=C:\追加\VoiceDock\data\browser-profile --no-first-run", prof));
Check("プロファイル: 大文字小文字・末尾の区切り", BrowserLauncher.UsesProfile(@"msedge.exe --user-data-dir=c:\追加\voicedock\DATA\browser-profile\ --type=renderer", prof));
Check("プロファイル: 普段使いの Edge は対象外", !BrowserLauncher.UsesProfile(@"msedge.exe --profile-directory=Default", prof));
Check("プロファイル: 別のフォルダは対象外", !BrowserLauncher.UsesProfile(@"msedge.exe --user-data-dir=C:\追加\VoiceDock\data\browser-profile2", prof));
Check("プロファイル: 上位のフォルダは対象外", !BrowserLauncher.UsesProfile(@"msedge.exe --user-data-dir=C:\追加\VoiceDock\data", prof));
Check("プロファイル: 起動引数が読めない場合は対象外", !BrowserLauncher.UsesProfile(null, prof));

// ── マイクの選択 ──
Check("マイク: 既定は Windows の既定", new AppSettings().MicrophoneDeviceId == "");
settings.Update(s => { s.MicrophoneDeviceId = "a1B2+/=_-c3"; s.MicrophoneLabel = "USB マイク"; });
var micReload = new SettingsService(log); micReload.Load();
Check("マイク: 選んだマイクを保存して読み直せる", micReload.Current.MicrophoneDeviceId == "a1B2+/=_-c3" && micReload.Current.MicrophoneLabel == "USB マイク");
settings.Update(s => { s.MicrophoneDeviceId = "x\",\"evil\":\"1"; s.MicrophoneLabel = "変"; });
Check("マイク: 想定外の文字を含む装置 ID は既定に戻す", settings.Current.MicrophoneDeviceId == "" && settings.Current.MicrophoneLabel == "");
settings.Update(s => { s.MicrophoneDeviceId = ""; s.MicrophoneLabel = ""; });

// ── 壊れた・手で編集したファイルへの備え ──
File.WriteAllText(AppPaths.SettingsFile, "{\"Hotkey\":null,\"UndoHotkey\":null,\"MicrophoneDeviceId\":null,\"MicrophoneLabel\":null," +
    "\"RecognitionLanguage\":null,\"WindowPlacements\":null,\"SilenceAutoStopSeconds\":60,\"OverlayPosition\":99}");
var nullSettings = new SettingsService(log); nullSettings.Load();
Check("設定: null が書かれていても、ほかの値は生かして読む",
    !nullSettings.ResetBecauseUnreadable && nullSettings.Current.SilenceAutoStopSeconds == 60
    && nullSettings.Current.Hotkey == "Ctrl+Space" && nullSettings.Current.MicrophoneDeviceId == ""
    && nullSettings.Current.WindowPlacements != null && nullSettings.Current.OverlayPosition == OverlayPosition.BottomCenter);
settings.Update(s => s.SilenceAutoStopSeconds = 30);

File.WriteAllText(AppPaths.DictionaryFile, "[null,{\"Wrong\":null,\"Correct\":\"x\"},{\"Wrong\":\"さとう\",\"Correct\":\"佐藤\"}]");
var nullDict = new DictionaryService(log); nullDict.Load();
Same("辞書: null の項目があっても落ちずに置き換える", nullDict.ApplyReplacements("サトウさん"), "佐藤さん");
dict.Replace(dict.Entries);   // 元の内容で書き戻す

// ── CSV の文字コード ──
System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
var sjisCsv = Path.Combine(home, "sjis.csv");
File.WriteAllBytes(sjisCsv, System.Text.Encoding.GetEncoding(932).GetBytes("読み,表記\r\nやまだ,山田\r\n"));
Check("CSV: Excel が保存した Shift-JIS も文字化けせずに読む", Csv.ReadText(sjisCsv).Contains("やまだ,山田"));
var utf8Csv = Path.Combine(home, "utf8.csv");
File.WriteAllText(utf8Csv, "読み,表記\r\nやまだ,山田\r\n", new System.Text.UTF8Encoding(true));
Check("CSV: UTF-8（BOM 付き）を読む", Csv.ReadText(utf8Csv).StartsWith("読み,表記"));

// ── CSV の読み込みと貼り付け ──
string CsvFile(string content)
{
    var path = Path.Combine(home, Guid.NewGuid().ToString("N") + ".csv");
    File.WriteAllText(path, content, new System.Text.UTF8Encoding(true));
    return path;
}
bool Rejects(Action read)
{
    try { read(); return false; }
    catch (InvalidDataException) { return true; }
}
var snippetCsv = CsvFile("読み（発話）,入力する本文\r\n住所,東京都\r\n");
var dictionaryCsv = CsvFile("読み・誤認識語,出したい表記,一致のしかた\r\nやまだ,山田,全体のみ\r\nさとう,,\r\n");
var dictTable = dict.ReadCsv(dictionaryCsv);
Check("CSV: 辞書を読む（見出しを除き、列の足りない行は飛ばした数に入れる。見出しは数えない）",
    dictTable.Entries.Count == 1 && dictTable.Entries[0].WholeOnly && dictTable.Skipped == 1, $"{dictTable.Entries.Count} / {dictTable.Skipped}");
Check("CSV: 調べただけでは辞書を変えない", dict.Entries.Count == 2);
Check("CSV: 辞書に定型文の CSV は読ませない", Rejects(() => dict.ReadCsv(snippetCsv)));
Check("CSV: 定型文に辞書の CSV は読ませない", Rejects(() => snip.ReadCsv(dictionaryCsv)));
Check("CSV: 空のファイルは断る", Rejects(() => dict.ReadCsv(CsvFile(""))) && Rejects(() => snip.ReadCsv(CsvFile(""))));
Check("CSV: 見出しだけのファイルは断る", Rejects(() => dict.ReadCsv(CsvFile("読み・誤認識語,出したい表記\r\n"))));
Check("CSV: 列が多い別の形式は断る", Rejects(() => dict.ReadCsv(CsvFile("a,b,c,d\r\n"))) && Rejects(() => snip.ReadCsv(CsvFile("a,b,c\r\n"))));
var snipTable = snip.ReadCsv(CsvFile("読み（発話）,入力する本文\r\n住所,\"1 行目\r\n2 行目\"\r\n署名,\r\n"));
Check("CSV: 定型文の件数は、本文の無い行を除いて数える",
    snipTable.Entries.Count == 1 && snipTable.Skipped == 1 && snipTable.Entries[0].Expansion == "1 行目\n2 行目");
var pasted = DictionaryService.ParsePaste("読み\t表記\r\nやまだ\t山田\r\nひとつだけ\r\n\r\n");
Check("貼り付け: 見出しと 1 列の行は飛ばす", pasted.Entries.Count == 1 && pasted.Skipped == 1, $"{pasted.Entries.Count} / {pasted.Skipped}");

// ── 定型文と重なるコマンド語 ──
var cmdSettings = new AppSettings { VoiceCommandsEnabled = true, KeyCommandsEnabled = true, UndoEnabled = true, RecognitionLanguage = "ja-JP" };
Check("コマンド語: 「改行」「まる。」「送信」「戻して」は定型文にできない",
    new[] { "改行", "まる。", "送信", "戻して" }.All(w => TextProcessor.IsCommandWord(w, cmdSettings)));
Check("コマンド語: 普通の言葉は使える", !TextProcessor.IsCommandWord("住所", cmdSettings));
cmdSettings.VoiceCommandsEnabled = false;
Check("コマンド語: コマンドがオフなら使える", !TextProcessor.IsCommandWord("改行", cmdSettings));

// ── 読み込みに失敗したときは保存しない ──
var dictionaryJson = File.ReadAllText(AppPaths.DictionaryFile);
File.WriteAllText(AppPaths.DictionaryFile, "こわれた内容");
File.Delete(AppPaths.DictionaryFile + ".bak");
var broken = new DictionaryService(log); broken.Load();
Check("辞書: 読めないときは保存せず、失敗を返す",
    broken.LoadFailed && !broken.Replace(new[] { new DictionaryEntry { Wrong = "a", Correct = "b" } })
    && File.ReadAllText(AppPaths.DictionaryFile) == "こわれた内容");
File.WriteAllText(AppPaths.DictionaryFile, dictionaryJson);

// ── Haas（この PC の中での認識）──
Check("認識方式: 既定はブラウザ", new AppSettings().SpeechEngine == SpeechEngineKind.Browser);
{
    var finals = new List<string>();
    var drafts = new List<string>();
    var live = new VoiceDock.Services.Haas.HaasLiveSession(a => $"{a.Length / 16000.0:F1}", finals.Add, drafts.Add);
    float[] Tone(double seconds) => Enumerable.Range(0, (int)(seconds * 16000)).Select(i => 0.2f * MathF.Sin(i * 0.1f)).ToArray();
    void Feed(float[] audio)
    {
        for (int i = 0; i < audio.Length; i += 800)
        {
            live.Push(audio.AsSpan(i, Math.Min(800, audio.Length - i)));
            while (live.Step()) { }
        }
    }
    Feed(new float[16000 * 3]);
    live.Flush();
    Check("Haas: 無音だけなら何も出さない", finals.Count == 0 && drafts.Count == 0, $"{finals.Count}/{drafts.Count}");
    Feed(Tone(3)); Feed(new float[16000 * 2]);
    Check("Haas: 無音で区切って確定する", finals.Count == 1 && drafts.Count >= 1, $"{finals.Count}/{drafts.Count}");
    Feed(Tone(2));
    live.Flush();
    Check("Haas: 止めたときに残りを確定する", finals.Count == 2, $"{finals.Count}");
    // 声が途切れた時点で読んでおき、確定のときに読み直さない（入力までの待ちを短くするため）
    int reads = 0, readsAtDraft = 0;
    var early = new VoiceDock.Services.Haas.HaasLiveSession(_ => { reads++; return "x"; }, _ => { }, _ => readsAtDraft = reads);
    early.Push(Tone(3)); while (early.Step()) { }
    for (int i = 0; i < 20; i++) { early.Push(new float[800]); while (early.Step()) { } }
    Check("Haas: 先に読んだ文章で確定し、読み直さない", reads == readsAtDraft && reads == 2, $"{reads}/{readsAtDraft}");
    Feed(Tone(20)); live.Flush();
    Check("Haas: 話し続けても上限で区切る", finals.Count >= 4, $"{finals.Count}");
}
{
    var store = new VoiceDock.Services.Haas.HaasModelStore(Path.Combine(home, "haas"));
    Check("Haas: モデルが無ければ未導入", !store.IsInstalled);
    Directory.CreateDirectory(store.Directory);
    File.WriteAllText(Path.Combine(store.Directory, "config.json"), "x");
    Check("Haas: 大きさの違うファイルは導入済みとみなさない", !store.IsInstalled);
    store.Delete();
    Check("Haas: 削除できる", !Directory.Exists(store.Directory));
}

// ── 辞書の言葉を認識の前に伝える（Haas） ──
{
    var before = dict.Entries.ToList();
    int version = dict.Version;
    dict.Replace(new[]
    {
        new DictionaryEntry { Wrong = "みょうげつ", Correct = "妙月" },
        new DictionaryEntry { Wrong = "りょうかい", Correct = "了解しました。", WholeOnly = true },
        new DictionaryEntry { Wrong = "じゅうしょ", Correct = new string('あ', 31) },
        new DictionaryEntry { Wrong = "", Correct = "空" },
    });
    var hintWords = dict.HintWords();
    Check("辞書: 先に伝える言葉（全体のみ・長文・読みの無いものは除く）", hintWords.Count == 1 && hintWords[0] == ("妙月", "みょうげつ"), string.Join(" / ", hintWords));
    int changed = dict.Version;
    dict.ApplyReplacements("みょうげつさん", countUsage: true);
    Check("辞書: 内容の変更だけを知らせる（使用回数では変わらない）", changed > version && dict.Version == changed);
    dict.Replace(before);

    var voc = new HaasVocabulary(new[] { new HaasWord("妙月", "みょうげつ"), new HaasWord("Haas", "ハース"), new HaasWord("許可証", "きょかしょ"), new HaasWord("角", "か") });
    Check("Haas の言葉: 1 文字の読みは伝えない", voc.Count == 3);
    Check("Haas の言葉: ひらがなの読みはカタカナでも伝える", voc.Spellings.Contains("みょうげつ") && voc.Spellings.Contains("ミョウゲツ"));
    Check("Haas の言葉: カタカナ語の途中には当てない", voc.Find("ハースト").Count == 0 && voc.Find("ハースです").Count == 1);
    Same("Haas の言葉: 英字を登録した表記にそろえ、読みは辞書に任せる", voc.FormatWritten("ＨＡＡＳとハース"), "Haasとハース");
    Same("Haas の言葉: 登録した言葉になる変更を採る", HaasGuard.Choose("許可書がなければ入れない。", "許可証がなければ入れない。", voc, true), "許可証がなければ入れない。");
    Same("Haas の言葉: 関係の無い変更は採らない", HaasGuard.Choose("今日は晴れです。", "京は腫れです。", voc, true), "今日は晴れです。");
    Same("Haas の言葉: 話していない言葉の書き足しは採らない", HaasGuard.Choose("そうですね。", "そうですねみょうげつ。", voc, true), "そうですね。");
    Same("Haas の言葉: 声が無ければ採らない", HaasGuard.Choose("許可書", "許可証", voc, false), "許可書");
    Check("Haas の言葉: 声の有無", !HaasGuard.HasSpeech(new float[1600]) && HaasGuard.HasSpeech(Enumerable.Repeat(0.05f, 1600).ToArray()));

    var tree = new HaasBoostingTree(new[] { new[] { 5, 6, 7 }, new[] { 6, 8 } }, 2.0);
    var first = tree.Advance(HaasBoostingTree.Root);
    var second = tree.Advance(first.Tokens[5].Next);
    Check("Haas の言葉: 言葉の途中で外れたら、足した点を戻す", first.Default == 0 && first.Tokens[5].Score == 2f && second.Default == -2f && second.Tokens[6].Score > 2f);
    Check("Haas の言葉: 途中から別の言葉に続けられる", tree.Advance(second.Tokens[6].Next).Tokens.ContainsKey(8));
}

// ── 入力欄の見分け方（2027-01-01 に Windows で実測した答え）──
{
    FocusSnapshot F(string type, string fw = "Chrome", bool? readOnly = null, bool text = false, bool pw = false) =>
        new(true, type, fw, IsPassword: pw, HasValue: readOnly != null, ValueReadOnly: readOnly == true, HasText: text);
    void Is(string label, FocusSnapshot s, FocusVerdict verdict, bool release)
    {
        Check($"入力欄の見分け: {label}", FocusClassifier.Classify(s) == verdict && FocusClassifier.CanRelease(s) == release,
            $"実際: {FocusClassifier.Classify(s)} / {FocusClassifier.CanRelease(s)}");
    }
    Is("ページの余白", F("Document", readOnly: true, text: true), FocusVerdict.NotEditable, false);
    Is("1 行の入力欄", F("Edit", readOnly: false, text: true), FocusVerdict.Editable, true);
    Is("書式つきの入力欄", F("Group", text: true), FocusVerdict.Editable, true);
    Is("ただの枠は、すぐ送るが入力待ちは入れない", F("Group"), FocusVerdict.Unknown, false);
    Is("読み取り専用の欄", F("Edit", readOnly: true, text: true), FocusVerdict.NotEditable, false);
    Is("パスワード", F("Edit", readOnly: false, text: true, pw: true), FocusVerdict.Password, false);
    Is("ボタン", F("Button"), FocusVerdict.NotEditable, false);
    Is("デスクトップの項目（書き換え可と答える）", F("ListItem", "Win32", readOnly: false), FocusVerdict.NotEditable, false);
    Is("読み込み中のエクスプローラー", F("Text", "DirectUI", readOnly: true), FocusVerdict.NotEditable, false);
    Is("メモ帳", F("Document", "Win32", text: true), FocusVerdict.Unknown, true);
    Is("タスクバーなどの枠", F("Pane", "Win32"), FocusVerdict.Unknown, false);
    Is("Excel のセル", F("DataItem", "", readOnly: false), FocusVerdict.Editable, true);
    Is("ほかのブラウザの、読み取り専用の文書", F("Document", "Gecko", readOnly: true, text: true), FocusVerdict.Unknown, false);
    Is("答えが無い", default, FocusVerdict.Unknown, false);
}

// ── 入力待ち ──
{
    var t0 = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    DateTime At(double seconds) => t0.AddSeconds(seconds);
    PendingQueue New() { var q = new PendingQueue(); q.Add(new PendingItem("文章", false, 1), t0); return q; }
    ReleaseProbe Pr(int window, string key = "a", bool ok = true, bool home = false) => new(window, key, ok, home);

    var q = New();
    Check("入力待ち: クリックしていない別の窓には入れない",
        q.Evaluate(Pr(2), At(1)) == PendingDecision.Wait && q.Evaluate(Pr(2), At(1.2)) == PendingDecision.Wait);
    q.NoteClick(2);
    Check("入力待ち: クリックした窓には、2 回続けてそろってから入れる",
        q.Evaluate(Pr(2), At(2.1)) == PendingDecision.Wait && q.Evaluate(Pr(2), At(2.3)) == PendingDecision.Release);

    q = New(); q.NoteClick(2);
    q.Evaluate(Pr(1, ok: false), At(1.1));
    Check("入力待ち: クリックで窓が切り替わるのが遅れても入れる",
        q.Evaluate(Pr(2), At(1.3)) == PendingDecision.Wait && q.Evaluate(Pr(2), At(1.5)) == PendingDecision.Release);

    q = New(); q.NoteClick(2);
    q.Evaluate(Pr(2), At(1.1));
    Check("入力待ち: 場所が変わったら数え直す",
        q.Evaluate(Pr(2, "b"), At(1.3)) == PendingDecision.Wait && q.Evaluate(Pr(2, "b"), At(1.5)) == PendingDecision.Release);

    q = New(); q.NoteClick(9);
    Check("入力待ち: タスクバーで切り替えただけの窓には入れない",
        q.Evaluate(Pr(3), At(1.1)) == PendingDecision.Wait && q.Evaluate(Pr(3), At(1.3)) == PendingDecision.Wait);

    q = New(); q.Add(new PendingItem("二つ目", false, 2), t0);
    Check("入力待ち: 履歴からコピーした分だけ外す", q.Remove(1)!.Text == "文章" && q.Remove(7) == null && q.Count == 1);

    q = New();
    Check("入力待ち: 元の入力先に戻ったら、クリックなしで入れる",
        q.Evaluate(Pr(1, home: true), At(1)) == PendingDecision.Wait && q.Evaluate(Pr(1, home: true), At(1.2)) == PendingDecision.Release);

    q = New();
    Check("入力待ち: 60 秒であきらめ、話し足すと延びる", q.Evaluate(Pr(1, home: true), At(60)) == PendingDecision.Expired);
    q.Add(new PendingItem("続き", false, 2), At(50));
    Check("入力待ち: 話し足すと延びる", !q.IsExpired(At(100)) && q.IsExpired(At(110)));

    q.Add(new PendingItem("\n", true, 0), At(51));
    Check("入力待ち: 記号は件数に数えない", q.TextCount == 2 && q.Count == 3);
    q.PopNewest();
    Check("入力待ち: 取り消しは新しいものから", q.PopNewest()!.Text == "続き" && q.Count == 1);
    q.Add(new PendingItem("\n", true, 0), At(52));
    q = New(); q.Add(new PendingItem("\n", true, 0), t0); q.PopNewest(); q.PopNewest();
    Check("入力待ち: 文章が無くなれば空になる", q.Count == 0);

    q = New(); IReadOnlyList<PendingItem> dropped = Array.Empty<PendingItem>();
    for (int i = 2; i <= PendingQueue.MaxItems + 1; i++) dropped = q.Add(new PendingItem("x", false, i), t0);
    Check("入力待ち: 多すぎたら古いものから外す", q.Count == PendingQueue.MaxItems && dropped.Single().HistoryId == 1);

    PendingItem[] Items(params (string, bool)[] list) => list.Select(x => new PendingItem(x.Item1, x.Item2, 0)).ToArray();
    Same("入力待ち: 日本語はそのままつなぐ", PendingQueue.Combine(Items(("一つ目", false), ("\n", true), ("二つ目", false)), false), "一つ目\n二つ目");
    Same("入力待ち: 英語は間にスペースを入れる", PendingQueue.Combine(Items(("hello", false), (",", true), ("how are you", false), ("fine", false)), true), "hello, how are you fine");

    Check("入力待ち: 既定はオン", new AppSettings().HoldTextWithoutInputField);
}

// ── 一時的に読めないファイル ──
var busy = Path.Combine(home, "busy.json");
SafeFile.WriteAllText(busy, "old"); SafeFile.WriteAllText(busy, "new");
using (var hold = new FileStream(busy, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
{
    _ = Task.Run(async () => { await Task.Delay(200); hold.Dispose(); });
    var read = SafeFile.ReadAllText(busy, null, out bool fromBak);
    Check("ほかのソフトが一時的に掴んでいても、控えへ切り替えずに読み直す", read == "new" && !fromBak, $"実際: {read} / 控え={fromBak}");
}

// バックアップの往復も新しい保存先で動く
var bak = Path.Combine(home, "backup.json");
new BackupService(settings, dict, snip, log).Save(bak);
Check("バックアップを保存・読み込みできる", File.Exists(bak) && BackupService.Load(bak).Dictionary.Count == 2);

// ── 文字を送る間の修飾キー（離したことにする・押し直す）──
{
    const ushort LCtrl = HeldModifierKeys.LCtrl, RCtrl = HeldModifierKeys.RCtrl, LShift = HeldModifierKeys.LShift, RAlt = HeldModifierKeys.RAlt;
    // 送ったキーが状態に反映される、Windows の GetAsyncKeyState と同じ動きの見せかけのキーボード
    (HeldModifierKeys Keys, HashSet<ushort> Down, List<string> Sent, Action<int> Limit) Keyboard(params ushort[] held)
    {
        var down = new HashSet<ushort>(held); var sent = new List<string>(); int limit = int.MaxValue;
        int Send(IReadOnlyList<KeyEvent> events)
        {
            int n = Math.Min(events.Count, limit);
            foreach (var e in events.Take(n))
            {
                sent.Add($"{e.Vk:X2}{(e.KeyUp ? "↑" : "↓")}");
                if (e.KeyUp) down.Remove(e.Vk); else down.Add(e.Vk);
            }
            return n;
        }
        return (new HeldModifierKeys(down.Contains, Send), down, sent, n => limit = n);
    }
    string Log(List<string> sent) => string.Join(" ", sent);

    var tog = Keyboard(LCtrl);
    tog.Keys.Restore(tog.Keys.Release(), HeldModifierKeys.ShouldRepress(pushToTalk: false, recordKeyDown: true));
    Same("修飾キー: 切り替え方式では押し直さない", Log(tog.Sent), "A2↑");
    Check("修飾キー: 切り替え方式では後で離すものも無い", tog.Keys.ReleaseRepressed() && tog.Sent.Count == 1);

    var p = Keyboard(LCtrl, LShift);
    p.Keys.Restore(p.Keys.Release(), HeldModifierKeys.ShouldRepress(pushToTalk: true, recordKeyDown: true));
    Same("修飾キー: 押しっぱなし方式で録音キーが押されていれば、同じ側を押し直す", Log(p.Sent), "A2↑ A0↑ A2↓ A0↓");
    Check("修飾キー: 録音キーが離れたら離す", p.Keys.ReleaseRepressed() && p.Down.Count == 0, Log(p.Sent));
    Same("修飾キー: 離したのは押し直した分だけ", Log(p.Sent), "A2↑ A0↑ A2↓ A0↓ A2↑ A0↑");
    p.Keys.ReleaseRepressed();
    Check("修飾キー: 二度は離さない", p.Sent.Count == 6, Log(p.Sent));

    var q = Keyboard(LCtrl);
    q.Keys.Restore(q.Keys.Release(), HeldModifierKeys.ShouldRepress(pushToTalk: true, recordKeyDown: false));
    Same("修飾キー: 押しっぱなし方式でも録音キーが離れていれば押し直さない", Log(q.Sent), "A2↑");

    var r = Keyboard(RCtrl, RAlt);
    r.Keys.Restore(r.Keys.Release(), true); r.Keys.ReleaseRepressed();
    Same("修飾キー: 右は右のまま扱う（左の「押した」を送らない）", Log(r.Sent), "A3↑ A5↑ A3↓ A5↓ A3↑ A5↑");
    Check("修飾キー: 右側のキーだけ拡張キーの印を付ける", HeldModifierKeys.NeedsExtendedFlag(RCtrl) && HeldModifierKeys.NeedsExtendedFlag(RAlt) && HeldModifierKeys.NeedsExtendedFlag(HeldModifierKeys.RShift)
        && !HeldModifierKeys.NeedsExtendedFlag(LCtrl) && !HeldModifierKeys.NeedsExtendedFlag(LShift));

    // 押し直した後に録音キーが離れ、「離した」を送る前に次の文章が届いたとき
    var s2 = Keyboard(LCtrl);
    s2.Keys.Restore(s2.Keys.Release(), true);
    s2.Keys.Restore(s2.Keys.Release(), false);
    Check("修飾キー: 続けて送っても押されたまま残らない", s2.Keys.ReleaseRepressed() && s2.Down.Count == 0, Log(s2.Sent));
    Same("修飾キー: 続けて送っても余分な「離した」を送らない", Log(s2.Sent), "A2↑ A2↓ A2↑");

    var g = Keyboard(LCtrl);
    g.Keys.Restore(g.Keys.Release(), true);
    g.Limit(0);
    g.Keys.Restore(g.Keys.Release(), false);
    g.Limit(9);
    Check("修飾キー: 次の文章のときに離せなくても、後で必ず離す", g.Keys.ReleaseRepressed() && g.Down.Count == 0, Log(g.Sent));

    var f = Keyboard(LCtrl, LShift);
    f.Keys.Restore(f.Keys.Release(), true);
    f.Limit(0);
    Check("修飾キー: 離せなかったら覚えておく", !f.Keys.ReleaseRepressed() && f.Down.Count == 2);
    f.Limit(1);
    Check("修飾キー: 一部だけ離せたら残りを覚えておく", !f.Keys.ReleaseRepressed() && f.Down.SetEquals(new[] { LShift }));
    f.Limit(9);
    Check("修飾キー: 次に呼べば残りを離す", f.Keys.ReleaseRepressed() && f.Down.Count == 0);

    var none = Keyboard();
    none.Keys.Restore(none.Keys.Release(), true);
    Check("修飾キー: 何も押していなければ何も送らない", none.Keys.ReleaseRepressed() && none.Sent.Count == 0);

    var paste = new KeyEvent[] { new(0x11, false), new(0x56, false), new(0x56, true), new(0x11, true) };
    string Left(int sent) => string.Join(" ", HeldModifierKeys.KeysLeftDown(paste, sent).Select(e => $"{e.Vk:X2}{(e.KeyUp ? "↑" : "↓")}"));
    Same("途中までしか送れなければ、押したままのキーを逆順に離す", Left(2), "56↑ 11↑");
    Same("途中までしか送れなければ、Ctrl だけ残っても離す", Left(3), "11↑");
    Same("すべて送れたら何も離さない", Left(4), "");
}

Directory.Delete(home, true);
Console.WriteLine($"OK {ok} 件 / NG {ng} 件");
Console.WriteLine(ng == 0 ? "=== すべて合格 ===" : $"=== {ng} 件 失敗 ===");
return ng == 0 ? 0 : 1;
