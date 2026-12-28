using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace KoePilot.Windows
{
    // One completed, stopped, failed or waiting-for-user run. Every string is
    // redacted and length-capped before it reaches this record; the file itself
    // is encrypted with Windows DPAPI for the current account.
    internal sealed class RunRecord
    {
        public string Id = "";
        public string Goal = "";
        public string State = "";
        public string Result = "";
        public string Title = "";
        public int Steps;
        public string StartedUtc = "";
        public string FinishedUtc = "";
        public List<string> Notes = new List<string>();

        public string StateLabel()
        {
            switch (State)
            {
                case "Completed": return "已完成";
                case "Failed": return "受阻/失败";
                case "Question": return "等待你决定";
                case "Stopped": return "已停止";
                default: return State;
            }
        }
    }

    internal sealed class RunHistoryStore
    {
        public const int MaxItems = 30;
        const int MaxGoalChars = 300, MaxResultChars = 500, MaxTitleChars = 120, MaxNoteChars = 240, MaxNotes = 6;
        readonly string filePath;
        readonly List<RunRecord> items = new List<RunRecord>();

        // Newest first.
        public IList<RunRecord> Items { get { return items.AsReadOnly(); } }

        internal RunHistoryStore(string path)
        {
            filePath = path;
            Load();
        }

        public RunRecord Record(string id, string goal, RunOutcomeState state, string message, int steps,
            string title, IEnumerable<string> notes)
        {
            var record = new RunRecord {
                Id = String.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N") : id,
                Goal = Clean(goal, MaxGoalChars),
                State = state.ToString(),
                Result = Clean(message, MaxResultChars),
                Title = Clean(title, MaxTitleChars),
                Steps = Math.Max(0, steps),
                StartedUtc = "",
                FinishedUtc = DateTime.UtcNow.ToString("o")
            };
            if (notes != null)
            {
                foreach (var note in notes)
                {
                    string cleanNote = Clean(note, MaxNoteChars);
                    if (cleanNote.Length == 0 || record.Notes.Contains(cleanNote)) continue;
                    record.Notes.Add(cleanNote);
                    if (record.Notes.Count >= MaxNotes) break;
                }
            }
            if (record.Goal.Length == 0 && record.Result.Length == 0) return record;
            // A run is finalized once. Replace a previous record with the same id
            // (e.g. a stop followed by a retry) rather than duplicating it.
            items.RemoveAll(r => r.Id == record.Id);
            items.Insert(0, record);
            if (items.Count > MaxItems) items.RemoveRange(MaxItems, items.Count - MaxItems);
            Save();
            return record;
        }

        public void Clear()
        {
            items.Clear();
            Save();
        }

        public void Remove(string id)
        {
            if (String.IsNullOrEmpty(id)) return;
            if (items.RemoveAll(r => r.Id == id) > 0) Save();
        }

        static string Clean(string value, int max)
        {
            return Timeline.Redact(value ?? "", max).Trim();
        }

        void Load()
        {
            items.Clear();
            try
            {
                if (String.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return;
                byte[] raw = ProtectedData.Unprotect(File.ReadAllBytes(filePath), null, DataProtectionScope.CurrentUser);
                try
                {
                    var loaded = new JavaScriptSerializer().Deserialize<List<RunRecord>>(Encoding.UTF8.GetString(raw));
                    if (loaded == null) return;
                    foreach (var record in loaded.Take(MaxItems))
                    {
                        if (record == null) continue;
                        record.Id = Clean(record.Id, 64);
                        record.Goal = Clean(record.Goal, MaxGoalChars);
                        record.Result = Clean(record.Result, MaxResultChars);
                        record.Title = Clean(record.Title, MaxTitleChars);
                        record.State = Clean(record.State, 24);
                        record.StartedUtc = Clean(record.StartedUtc, 40);
                        record.FinishedUtc = Clean(record.FinishedUtc, 40);
                        if (String.IsNullOrEmpty(record.Id)) record.Id = Guid.NewGuid().ToString("N");
                        if (record.Notes == null) record.Notes = new List<string>();
                        record.Notes = record.Notes.Take(MaxNotes)
                            .Select(n => Clean(n, MaxNoteChars)).Where(n => n.Length > 0).ToList();
                        if (record.Goal.Length == 0 && record.Result.Length == 0) continue;
                        items.Add(record);
                    }
                }
                finally { Array.Clear(raw, 0, raw.Length); }
            }
            catch (Exception) { }
        }

        void Save()
        {
            if (String.IsNullOrEmpty(filePath)) return;
            try
            {
                string dir = Path.GetDirectoryName(filePath);
                if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                byte[] raw = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(items));
                string scratch = filePath + "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllBytes(scratch, ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser));
                    if (File.Exists(filePath)) File.Replace(scratch, filePath, null);
                    else File.Move(scratch, filePath);
                }
                finally
                {
                    Array.Clear(raw, 0, raw.Length);
                    if (File.Exists(scratch)) File.Delete(scratch);
                }
            }
            catch (Exception) { }
        }
    }
}
