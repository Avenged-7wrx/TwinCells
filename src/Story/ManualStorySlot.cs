// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace TwinCells.Story;

internal enum StoryWritePoint { BeforeReceipt, AfterReceipt, BeforeStage, BeforeReplace, AfterReplace, AfterReopen }

// A slot lock is shared by the journal, native autosave, recovery and slot replacement.
// Receipts are immutable. HEAD is only a field-verified publication cursor, never
// the authority for which accepted effects exist.
internal sealed class ManualStorySlot
{
    private sealed record Identity(Guid Incarnation, string? Owner);
    private sealed record Replacement(Identity Next, string? Old, string? Target);
    private sealed record Entry(StoryCursor Parent, StoryFact Fact);
    private sealed record Publication(StoryPlayer Owner, StoryCursor Cursor, string? Old, string Image, StoryFields Fields);
    private static readonly object ProcessLock = new();
    private readonly string root, live;
    private readonly IStoryImageCodec codec;
    private readonly Action<StoryWritePoint>? interrupt;
    internal bool Exists => Directory.Exists(root);

    internal ManualStorySlot(string msave, int slot, IStoryImageCodec codec, Action<StoryWritePoint>? interrupt = null)
    {
        if (slot < 0 || !Path.IsPathFullyQualified(msave)) throw new ArgumentException("Invalid MSave location");
        string stem = "user_" + slot.ToString(CultureInfo.InvariantCulture);
        live = Path.Combine(msave, stem + ".dat");
        root = Path.Combine(msave, stem + ".story-v1");
        this.codec = codec;
        this.interrupt = interrupt;
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string? Digest(string path) => File.Exists(path) ? Hash(File.ReadAllBytes(path)) : null;
    private static byte[] Seal<T>(T value)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(value);
        return [.. SHA256.HashData(data), .. data];
    }
    private static T Open<T>(string path) where T : class
    {
        byte[] data = File.ReadAllBytes(path);
        if (data.Length <= 32 || !SHA256.HashData(data.AsSpan(32)).AsSpan().SequenceEqual(data.AsSpan(0,32)))
            throw new InvalidDataException("Invalid story checksum: " + Path.GetFileName(path));
        return JsonSerializer.Deserialize<T>(data.AsSpan(32)) ?? throw new InvalidDataException("Missing story record");
    }

    // All temps are on the target volume. The file is flushed before either
    // namespace operation. A crash can leave an unreferenced temp, never a partial record.
    private static void Put(string path, byte[] bytes, string? backup = null, bool createOnly = false)
    {
        string tmp = path + ".tmp";
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(true);
        }
        if (createOnly || !File.Exists(path)) File.Move(tmp, path);
        else File.Replace(tmp, path, backup);
    }

    private string At(string name) => Path.Combine(root,name);
    private T Locked<T>(Func<T> body)
    {
        lock (ProcessLock)
        {
            Directory.CreateDirectory(root);
            using var lease = new FileStream(At("writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            FinishReplacement();
            return body();
        }
    }

    private Identity? Current() => File.Exists(At("identity")) ? Open<Identity>(At("identity")) : null;
    private string Archive(Identity id) => At(id.Incarnation.ToString("N"));
    private void FinishReplacement()
    {
        if (!File.Exists(At("replacement"))) return;
        var intent = Open<Replacement>(At("replacement"));
        var actual = Digest(live);
        if (actual != intent.Target)
        {
            if (actual != intent.Old) throw new IOException("Slot changed during import or delete");
            if (intent.Target == null) File.Delete(live);
            else
            {
                if (Digest(At("import.dat")) != intent.Target) throw new InvalidDataException("Incomplete slot import");
                if (File.Exists(live)) File.Replace(At("import.dat"),live,null);
                else File.Move(At("import.dat"),live);
            }
        }
        if (Digest(live) != intent.Target) throw new IOException("Replacement slot failed readback");
        // This is the existing manual CoopId sidecar of precisely this slot.
        File.Delete(Path.ChangeExtension(live,".coop.json"));
        Put(At("identity"), Seal(intent.Next));
        File.Delete(At("replacement"));
    }

    internal void ReplaceProfile(byte[]? imported)
    {
        Locked(() =>
        {
            if (imported != null) codec.Inspect(imported);
            if (Current() is { Owner: not null } old) new Store(this,old.Incarnation,old.Owner,false).Recover(null);
            if (imported != null) Put(At("import.dat"), imported);
            Put(At("replacement"), Seal(new Replacement(new(Guid.NewGuid(),null), Digest(live),
                imported == null ? null : Hash(imported))));
            FinishReplacement();
            return true;
        });
    }

    internal Store Select(string playerId, bool host)
    {
        return Locked(() =>
        {
            var previous = Current();
            var id = previous ?? new Identity(Guid.NewGuid(),null);
            if (!new StoryPlayer(playerId,id.Incarnation).Valid() || (id.Owner != null && id.Owner != playerId))
                throw new IOException("Manual slot belongs to a different participant");
            if (id.Owner == null)
            {
                id = id with { Owner = playerId };
                Directory.CreateDirectory(Archive(id));
                byte[] initial = File.Exists(live) ? File.ReadAllBytes(live) : codec.EmptyProfile();
                try { codec.Inspect(initial); }
                catch (InvalidDataException) when (previous==null)
                {
                    // Only first adoption may use the legacy SaveGuard generations.
                    // After an import those backups belong to the previous incarnation.
                    initial=LastValidLegacyBackup();
                    Put(live,initial,Path.Combine(Archive(id),"native.damaged"));
                }
                if (!File.Exists(live)) Put(live,initial,createOnly:true);
                Put(Path.Combine(Archive(id),"native.prev"),initial);
                Put(At("identity"),Seal(id));
            }
            var writer = Guid.NewGuid();
            var store = new Store(this,id.Incarnation,playerId,host,writer);
            store.Recover(null);
            Put(At("selected-writer"),Seal(writer.ToString("N")));
            return store;
        });
    }

    private byte[] LastValidLegacyBackup()
    {
        foreach (var suffix in new[]{".bak",".bak2"})
        {
            if (!File.Exists(live+suffix)) continue;
            var bytes=File.ReadAllBytes(live+suffix);
            try { codec.Inspect(bytes); return bytes; }
            catch (InvalidDataException) { continue; }
        }
        throw new InvalidDataException("No valid local manual save generation");
    }

    // No disk or native work for a pristine solo/manual slot. A cold co-op
    // read locates the owner by the durable physical incarnation, without a peer.
    internal StoryHistory? RecoverExisting(Func<byte[]>? hostImage = null,string? lineage = null)
    {
        if (!Exists) return null;
        return Locked(() => Current() is { Owner: not null } id ?
            new Store(this,id.Incarnation,id.Owner,hostImage != null).Recover(hostImage,lineage) : null);
    }

    internal bool Retired(string? coopId) => Exists && Locked(() => Current() is { Owner: not null } id &&
        new Store(this,id.Incarnation,id.Owner,false).IsRetired(coopId));

    internal sealed class Store : IStoryProgressStore
    {
        private readonly ManualStorySlot slot;
        private readonly Identity id;
        private readonly bool host;
        private readonly Guid writer;
        private bool active = true;
        internal Store(ManualStorySlot slot, Guid incarnation, string owner, bool host, Guid writer = default)
        { this.slot=slot; id=new(incarnation,owner); Player=new(owner,incarnation); this.host=host; this.writer=writer; }
        public StoryPlayer Player { get; }
        public string? PairKey => null;
        private string At(string name) => Path.Combine(slot.Archive(id),name);
        internal void RetireWriter() { lock (ProcessLock) active=false; }
        private void CheckBinding()
        {
            if (!active || slot.Current() != id || writer==Guid.Empty ||
                Open<string>(slot.At("selected-writer"))!=writer.ToString("N")) throw new IOException("Stale manual story writer");
        }

        private sealed class Ledger
        {
            internal readonly List<StoryFact> Facts = new();
            internal readonly List<StoryCursor> Cursors = [StoryCursor.Empty];
            internal readonly Dictionary<StoryEventId,int> Ids = new();
            internal StoryCursor Tip => Cursors[^1];
            internal bool Contains(StoryCursor c) => c.Number >= 0 && c.Number < Cursors.Count && Cursors[(int)c.Number] == c;
        }

        private Ledger Load()
        {
            var ledger = new Ledger();
            foreach (var path in Directory.EnumerateFiles(slot.Archive(id),"*.receipt").OrderBy(p=>p,StringComparer.Ordinal))
            {
                int next = ledger.Cursors.Count;
                var e = Open<Entry>(path);
                if (path != ReceiptPath(next) || e.Parent != ledger.Tip || !e.Fact.Valid() || e.Fact.Player != Player ||
                    !ledger.Ids.TryAdd(e.Fact.Id,next)) throw new InvalidDataException("Broken story receipt chain");
                ledger.Facts.Add(e.Fact);
                ledger.Cursors.Add(new(next,Digest(path)!));
            }
            return ledger;
        }
        private string ReceiptPath(int number) => At(number.ToString("D10",CultureInfo.InvariantCulture) + ".receipt");
        internal bool IsRetired(string? coopId) => Load().Facts.Any(f=>f.Terminal && f.Id.CoopId==coopId);

        public StoryCursor Append(StoryCursor parent, StoryFact fact) => slot.Locked(() =>
        {
            CheckBinding();
            if (!fact.Valid() || fact.Player != Player) throw new InvalidDataException("Misaddressed story fact");
            var log = Load();
            if (log.Ids.TryGetValue(fact.Id,out var number))
                return fact == log.Facts[number-1] ? log.Cursors[number] : throw new IOException("Conflicting story event ID");
            if (log.Tip != parent) throw new IOException("Divergent story parent");
            var bytes = Seal(new Entry(parent,fact));
            slot.interrupt?.Invoke(StoryWritePoint.BeforeReceipt);
            Put(ReceiptPath(log.Cursors.Count),bytes,createOnly:true);
            slot.interrupt?.Invoke(StoryWritePoint.AfterReceipt);
            return new StoryCursor(log.Cursors.Count,Hash(bytes));
        });

        private Publication? Head(Ledger log)
        {
            foreach (var name in new[]{"HEAD","HEAD.prev"})
            {
                if (!File.Exists(At(name))) continue;
                Publication p;
                try { p=Open<Publication>(At(name)); }
                catch (InvalidDataException) { continue; } // rebuild the cache using the immutable receipts
                if (p.Owner != Player || !log.Contains(p.Cursor)) throw new InvalidDataException("Divergent published story parent");
                return p;
            }
            return null;
        }

        public StoryHistory Read() => slot.Locked(() =>
        {
            CheckBinding();
            var log=Load();
            return new StoryHistory(log.Tip,Head(log)?.Cursor ?? StoryCursor.Empty,log.Facts.AsReadOnly());
        });
        public StoryHistory Checkpoint() => slot.Locked(()=> {CheckBinding(); return Recover(null);});
        internal StoryHistory SaveHost(Func<byte[]> capture,string? lineage=null) => slot.Locked(()=>
        {
            CheckBinding();
            if (!host) throw new InvalidOperationException("Client world save blocked");
            return Recover(capture,lineage);
        });

        private void FinishPublication(Publication p, Ledger log, bool preserveBackup)
        {
            if (p.Owner != Player || !log.Contains(p.Cursor)) throw new InvalidDataException("Wrong pending story publication");
            var actual = Digest(slot.live);
            if (actual != p.Image)
            {
                if (actual != p.Old) throw new IOException("Native slot changed during story publication");
                string stage=At("next.dat");
                if (Digest(stage) != p.Image) throw new InvalidDataException("Missing prepared native image");
                slot.interrupt?.Invoke(StoryWritePoint.BeforeReplace);
                if (File.Exists(slot.live)) File.Replace(stage,slot.live,preserveBackup ? null : At("native.prev"));
                else File.Move(stage,slot.live);
                slot.interrupt?.Invoke(StoryWritePoint.AfterReplace);
            }
            byte[] reopened=File.ReadAllBytes(slot.live);
            if (Hash(reopened) != p.Image || slot.codec.Inspect(reopened) != p.Fields)
                throw new InvalidDataException("Published story fields failed cold readback");
            slot.interrupt?.Invoke(StoryWritePoint.AfterReopen);
            Put(At("HEAD"),Seal(p),At("HEAD.prev"));
            File.Delete(At("pending"));
        }

        internal StoryHistory Recover(Func<byte[]>? capture,string? lineage=null)
        {
            var log=Load();
            if (File.Exists(At("pending"))) FinishPublication(Open<Publication>(At("pending")),log,File.Exists(At("bad-base")));
            var head=Head(log);
            byte[]? original=File.Exists(slot.live) ? File.ReadAllBytes(slot.live) : null;
            var oldHash=original==null ? null : Hash(original);
            byte[] image=capture?.Invoke() ?? original ?? Array.Empty<byte>();
            StoryFields fields;
            bool damaged=false;
            try { fields=slot.codec.Inspect(image); }
            catch (InvalidDataException) when (capture == null && File.Exists(At("native.prev")))
            {
                image=File.ReadAllBytes(At("native.prev"));
                fields=slot.codec.Inspect(image);
                damaged=true;
            }
            if (capture==null && !damaged && head!=null && head.Image==oldHash)
            {
                if (fields!=head.Fields) throw new InvalidDataException("Verified native fields disagree on reopen");
                if (head.Cursor==log.Tip) return new(log.Tip,log.Tip,log.Facts.AsReadOnly());
            }
            // A newly captured authoritative image may predate any or all receipts.
            // A known published image starts exactly at its verified cursor.
            int published=damaged || head==null ? 0 : (int)head.Cursor.Number;
            int start=capture==null && !damaged && head?.Image==oldHash ? published : 0;
            var target=fields;
            for (int i=start;i<log.Facts.Count;i++)
            {
                var f=log.Facts[i];
                var effect=f.Effects;
                if (i<published && (capture==null || lineage!=f.Id.CoopId))
                    effect=new(effect.Items,effect.BossCellHead);
                target=new(StoryProjection.Merge(target.Profile,f.Before,effect),
                    target.RunProfile==null ? null : StoryProjection.Merge(target.RunProfile,f.Before,effect));
            }
            if (fields != target) image=slot.codec.Project(image,target);
            var proposed=new Publication(Player,log.Tip,oldHash,Hash(image),target);
            if (oldHash != proposed.Image)
            {
                if (slot.codec.Inspect(image) != target) throw new InvalidDataException("Staged story fields failed verification");
                slot.interrupt?.Invoke(StoryWritePoint.BeforeStage);
                Put(At("next.dat"),image);
            }
            if (damaged) Put(At("bad-base"),Array.Empty<byte>()); else File.Delete(At("bad-base"));
            Put(At("pending"),Seal(proposed));
            FinishPublication(proposed,log,damaged);
            return new(log.Tip,log.Tip,log.Facts.AsReadOnly());
        }
    }
}
