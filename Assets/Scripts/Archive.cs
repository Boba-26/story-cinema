using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace StoryCinema
{
    [Serializable]
    internal sealed class Story
    {
        public string Id, Prompt, Notes, Mode;
        public override string ToString() => Prompt;
    }

    [Serializable]
    internal sealed class SceneText
    {
        public string title, narration, visual, state, speech;
    }

    internal sealed class Scene
    {
        public int Number;
        public SceneText Text;
        public bool HasImage, HasVoice, FrameNeedsReview;
    }

    internal sealed class Archive : IDisposable
    {
        private IntPtr db;
        private const string Dll = "winsqlite3";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open(byte[] path, out IntPtr db);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close(IntPtr db);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_errmsg(IntPtr db);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int count, out IntPtr stmt, IntPtr tail);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_text(IntPtr stmt, int index, byte[] value, int length, IntPtr destroy);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_blob(IntPtr stmt, int index, byte[] value, int length, IntPtr destroy);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_int(IntPtr stmt, int index, int value);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_int(IntPtr stmt, int index);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_text(IntPtr stmt, int index);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_blob(IntPtr stmt, int index);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_bytes(IntPtr stmt, int index);

        public Archive(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            try
            {
                Check(sqlite3_open(Utf8(path), out db));
                Run("PRAGMA busy_timeout=4000");
                Run("PRAGMA foreign_keys=ON");
                Run("PRAGMA journal_mode=WAL");
                Run(@"CREATE TABLE IF NOT EXISTS stories (
                    id TEXT PRIMARY KEY, prompt TEXT NOT NULL, notes TEXT NOT NULL,
                    mode TEXT NOT NULL, created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP)");
                Run(@"CREATE TABLE IF NOT EXISTS scenes (
                    story_id TEXT NOT NULL REFERENCES stories(id) ON DELETE CASCADE,
                    number INTEGER NOT NULL CHECK(number BETWEEN 1 AND 15),
                    title TEXT NOT NULL, narration TEXT NOT NULL, visual TEXT NOT NULL,
                    png BLOB, wav BLOB, PRIMARY KEY(story_id, number))");
                Run(@"CREATE TABLE IF NOT EXISTS story_work (
                    story_id TEXT PRIMARY KEY REFERENCES stories(id) ON DELETE CASCADE,
                    plan TEXT NOT NULL DEFAULT '', outcome TEXT NOT NULL DEFAULT '')");
                Run(@"CREATE TABLE IF NOT EXISTS scene_work (
                    story_id TEXT NOT NULL, number INTEGER NOT NULL,
                    state TEXT NOT NULL DEFAULT '', speech TEXT NOT NULL DEFAULT '',
                    PRIMARY KEY(story_id, number),
                    FOREIGN KEY(story_id,number) REFERENCES scenes(story_id,number) ON DELETE CASCADE)");
                Run(@"CREATE TABLE IF NOT EXISTS frame_review (
                    story_id TEXT NOT NULL, number INTEGER NOT NULL, PRIMARY KEY(story_id,number),
                    FOREIGN KEY(story_id,number) REFERENCES scenes(story_id,number) ON DELETE CASCADE)");
            }
            catch { Dispose(); throw; }
        }

        public Story Create(string prompt, string notes, string mode)
        {
            var story = new Story { Id = Guid.NewGuid().ToString("N"), Prompt = prompt, Notes = notes, Mode = mode };
            Run("INSERT INTO stories(id,prompt,notes,mode) VALUES(?,?,?,?)", story.Id, prompt, notes, mode);
            return story;
        }

        public List<Story> Stories() => Read("SELECT id,prompt,notes,mode FROM stories ORDER BY created DESC,rowid DESC",
            s => new Story { Id = String(s, 0), Prompt = String(s, 1), Notes = String(s, 2), Mode = String(s, 3) });

        public List<Scene> Scenes(string id) => Read(@"SELECT s.number,title,narration,visual,png IS NOT NULL,wav IS NOT NULL,
            state,speech,r.number IS NOT NULL FROM scenes s LEFT JOIN scene_work w USING(story_id,number)
            LEFT JOIN frame_review r USING(story_id,number) WHERE s.story_id=? ORDER BY s.number", s => new Scene {
                Number = sqlite3_column_int(s, 0),
                Text = new SceneText { title = String(s, 1), narration = String(s, 2), visual = String(s, 3),
                    state = String(s, 6), speech = String(s, 7) },
                HasImage = sqlite3_column_int(s, 4) != 0, HasVoice = sqlite3_column_int(s, 5) != 0 &&
                    (string.IsNullOrEmpty(String(s, 7)) || String(s, 7) == SpeechText.Prepare(String(s, 2))),
                FrameNeedsReview = sqlite3_column_int(s, 8) != 0
            }, id);

        public string StoryData(string id, bool plan) => Read(
            plan ? "SELECT plan FROM story_work WHERE story_id=?" : "SELECT outcome FROM story_work WHERE story_id=?",
            s => String(s, 0), id).Find(_ => true);

        public void SaveStoryData(string id, bool plan, string json)
        {
            Run("INSERT OR IGNORE INTO story_work(story_id) VALUES(?)", id);
            Run(plan ? "UPDATE story_work SET plan=? WHERE story_id=?" :
                "UPDATE story_work SET outcome=? WHERE story_id=?", json, id);
        }

        public void Add(string id, int number, SceneText scene)
        {
            Run("BEGIN IMMEDIATE");
            try
            {
                Run("INSERT INTO scenes(story_id,number,title,narration,visual) VALUES(?,?,?,?,?)",
                    id, number, scene.title, scene.narration, "");
                Run("INSERT INTO scene_work(story_id,number,state) VALUES(?,?,?)", id, number, scene.state);
                Run("COMMIT");
            }
            catch { Run("ROLLBACK"); throw; }
        }

        public void Edit(string id, int number, string title, string narration)
        {
            Run("BEGIN IMMEDIATE");
            try
            {
                Run("UPDATE scenes SET title=?,narration=?,visual='',png=NULL,wav=NULL WHERE story_id=? AND number=?",
                    title, narration, id, number);
                Run("DELETE FROM scenes WHERE story_id=? AND number>?", id, number);
                Run("DELETE FROM scene_work WHERE story_id=? AND number=?", id, number);
                Run("DELETE FROM frame_review WHERE story_id=? AND number=?", id, number);
                Run("UPDATE story_work SET plan='',outcome='' WHERE story_id=?", id);
                Run("COMMIT");
            }
            catch { Run("ROLLBACK"); throw; }
        }

        public void SetVisual(string id, int number, string text) =>
            Run("UPDATE scenes SET visual=? WHERE story_id=? AND number=?", text, id, number);

        public void SetSpeech(string id, int number, string text)
        {
            Run("INSERT OR IGNORE INTO scene_work(story_id,number) VALUES(?,?)", id, number);
            Run("UPDATE scene_work SET speech=? WHERE story_id=? AND number=?", text, id, number);
        }

        public void SaveMedia(string id, int number, bool image, byte[] bytes, string customFrame,
            string speech = null, bool frameNeedsReview = false)
        {
            Run("BEGIN IMMEDIATE");
            try
            {
                if (image)
                {
                    if (customFrame == null) Run("UPDATE scenes SET png=? WHERE story_id=? AND number=?", bytes, id, number);
                    else Run("UPDATE scenes SET png=?,visual=? WHERE story_id=? AND number=?", bytes, customFrame, id, number);
                    Run(frameNeedsReview ? "INSERT OR IGNORE INTO frame_review(story_id,number) VALUES(?,?)" :
                        "DELETE FROM frame_review WHERE story_id=? AND number=?", id, number);
                }
                else
                {
                    if (speech != null) SetSpeech(id, number, speech);
                    Run("UPDATE scenes SET wav=? WHERE story_id=? AND number=?", bytes, id, number);
                }
                Run("COMMIT");
            }
            catch { Run("ROLLBACK"); throw; }
        }

        public byte[] Media(string id, int number, bool image) =>
            Read(image ? "SELECT png FROM scenes WHERE story_id=? AND number=?" :
                "SELECT wav FROM scenes WHERE story_id=? AND number=?", s =>
                    Bytes(sqlite3_column_blob(s, 0), sqlite3_column_bytes(s, 0)), id, number).Find(b => b != null);

        private void Run(string sql, params object[] args) => Read<object>(sql, _ => null, args);

        private List<T> Read<T>(string sql, Func<IntPtr, T> row, params object[] args)
        {
            int status = sqlite3_prepare_v2(db, Utf8(sql), -1, out var stmt, IntPtr.Zero);
            try
            {
                Check(status);
                var transient = new IntPtr(-1);
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] is int number) Check(sqlite3_bind_int(stmt, i + 1, number));
                    else if (args[i] is byte[] blob) Check(sqlite3_bind_blob(stmt, i + 1, blob, blob.Length, transient));
                    else
                    {
                        byte[] data = Utf8((string)args[i]);
                        Check(sqlite3_bind_text(stmt, i + 1, data, data.Length - 1, transient));
                    }
                }
                var result = new List<T>();
                while ((status = sqlite3_step(stmt)) == 100) result.Add(row(stmt));
                if (status != 101) Check(status);
                return result;
            }
            finally { if (stmt != IntPtr.Zero) sqlite3_finalize(stmt); }
        }

        private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value + "\0");
        private static string String(IntPtr stmt, int i) =>
            Encoding.UTF8.GetString(Bytes(sqlite3_column_text(stmt, i), sqlite3_column_bytes(stmt, i)) ?? Array.Empty<byte>());
        private static byte[] Bytes(IntPtr ptr, int size)
        {
            if (ptr == IntPtr.Zero) return null;
            var data = new byte[size];
            Marshal.Copy(ptr, data, 0, size);
            return data;
        }

        private void Check(int status)
        {
            if (status != 0) throw new InvalidOperationException($"SQLite {status}: {Marshal.PtrToStringAnsi(sqlite3_errmsg(db))}");
        }

        public void Dispose()
        {
            if (db != IntPtr.Zero) sqlite3_close(db);
            db = IntPtr.Zero;
        }
    }
}
