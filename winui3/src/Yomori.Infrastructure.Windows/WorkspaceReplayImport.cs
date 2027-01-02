using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public sealed partial class LocalCalendar
{
    // ApplyTaskEdit already owns the writer gate and has checked the operation,
    // the editor identity, the version and the revision. No execution grant here.
    private void SaveReplayAssets(TaskLibrarySession library, ReplaySubmission<TaskConfig> bundle,
        CalendarDocument before, UndoState undo)
    {
        var files = Workspace.ReplayImport.Validate(bundle, library.Draft!);
        bool Unused(CalendarDocument doc, UndoState stack) => stack.Steps.Select(s => s.Before).Append(doc)
            .SelectMany(d => d.Library).SelectMany(d => d.Task.Subtasks)
            .All(s => !files.ContainsKey(s.ProfilePath));
        if (!Unused(before, undo)) throw new InvalidDataException();
        using var transaction = new Workspace.ReplayImport(_workspace);
        try
        {
            transaction.Publish(files);
            library.Save();
        }
        catch
        {
            // A failed reply or a post-replace exception is not proof of rollback.
            // Keep the pins while reading back the authoritative calendar and undo.
            // CalendarStore.Read can return an empty document when the store is
            // missing. Never take that default for proof that a commit failed.
            if (File.Exists(Path.Combine(_directory, CalendarImport.CalendarFileName)))
            {
                var current = Read();
                if (current.Revision == before.Revision && Unused(current, UndoAt(current.Revision)))
                    transaction.Rollback();
            }
            throw;
        }
    }
}

public sealed partial class Workspace
{
    internal sealed class ReplayImport : IDisposable
    {
        private readonly string _directory;
        private readonly List<SafeFileHandle> _directories = [];
        private readonly List<(FileStream File, ProxySettingsJournal.Evidence Identity, string Leaf)> _pins = [];

        internal static Dictionary<string, ReplayBlob> Validate(ReplaySubmission<TaskConfig> bundle, TaskConfig task)
        {
            try
            {
                if (bundle.Profiles is not { Length: > 0 } || bundle.Templates == null ||
                    bundle.Profiles.Length + bundle.Templates.Length > ReplayImportFormat.MaxFiles)
                    throw new InvalidDataException();
                var files = new Dictionary<string, ReplayBlob>(StringComparer.OrdinalIgnoreCase);
                var ids = new HashSet<Guid>();
                var used = new HashSet<string>(StringComparer.Ordinal);
                long total = 0;
                void Check(ReplayBlob blob, string extension, int limit)
                {
                    if (blob == null || blob.Id == Guid.Empty || !ids.Add(blob.Id) || blob.Bytes is not { Length: > 0 } ||
                        blob.Bytes.Length > limit || (total += blob.Bytes.Length) > TaskEditorWire.Limit ||
                        blob.Digest != TaskEditorWire.Digest(blob.Bytes)) throw new InvalidDataException();
                    files.Add(ReplayLeaf(blob.Id.ToString("N") + extension, extension), blob);
                }
                // Validate the complete graph before creating anything. Publish images first.
                foreach (var image in bundle.Templates) Check(image, ".png", ReplayImportFormat.MaxPng);
                foreach (var profile in bundle.Profiles) Check(profile, ".json", TaskEditorWire.ChunkSize);
                var modes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var step in task.Subtasks.Where(s => s.Kind == SubtaskConfig.GuiClickKind && s.ProfilePath.Length != 0))
                {
                    if (step.Locator == "uia" && !files.ContainsKey(step.ProfilePath)) continue;
                    var leaf = ReplayLeaf(step.ProfilePath, ".json");
                    if (!files.TryGetValue(leaf, out var profile)) continue; // existing controlled reference
                    if (leaf != profile.Id.ToString("N") + ".json") throw new InvalidDataException();
                    if (modes.TryGetValue(leaf, out var previous))
                    {
                        if (previous != step.Locator) throw new InvalidDataException();
                        continue;
                    }
                    modes.Add(leaf, step.Locator);
                    var json = ReplayImportFormat.Read(profile.Bytes, step.Locator);
                    used.Add(leaf);
                    if (step.Locator != "template") continue;
                    foreach (var entry in json["steps"]!.AsArray())
                    {
                        var name = ReplayLeaf(entry!["imageFile"]!.GetValue<string>(), ".png");
                        if (!files.TryGetValue(name, out var image) || name != image.Id.ToString("N") + ".png")
                            throw new InvalidDataException();
                        used.Add(name);
                    }
                }
                if (used.Count != files.Count) throw new InvalidDataException();
                foreach (var image in bundle.Templates) ValidatePng(image.Bytes);
                return files;
            }
            catch (Exception ex) when (ex is KeyNotFoundException or FormatException or ExternalException or JsonException)
            {
                throw new InvalidDataException("定位素材格式无效。");
            }
        }

        private static void ValidatePng(byte[] bytes)
        {
            ReadOnlySpan<byte> png = bytes;
            if (png.Length < 45 || !png[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                BinaryPrimitives.ReadInt32BigEndian(png[8..]) != 13 || !png[12..16].SequenceEqual("IHDR"u8) ||
                !png[^12..].SequenceEqual(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 }))
                throw new InvalidDataException();
            var width = BinaryPrimitives.ReadInt32BigEndian(png[16..]);
            var height = BinaryPrimitives.ReadInt32BigEndian(png[20..]);
            if (width <= 0 || height <= 0 || (long)width * height > ReplayImportFormat.MaxPixels)
                throw new InvalidDataException();
            try
            {
                using var input = new MemoryStream(bytes, writable: false);
                using var image = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: true);
                if (image.RawFormat.Guid != ImageFormat.Png.Guid || image.Width != width || image.Height != height)
                    throw new InvalidDataException();
            }
            catch (OutOfMemoryException) { throw new InvalidDataException("无法解码模板。"); }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
            uint disposition, uint attributes, IntPtr template);

        internal ReplayImport(Workspace workspace)
        {
            _directory = workspace.Scripts;
            // Pin each parent from the root down, refusing redirection and rename.
            // Opening the reparse point itself avoids following a late substitution.
            var parents = new Stack<string>();
            for (var d = new DirectoryInfo(_directory); d != null; d = d.Parent) parents.Push(d.FullName);
            try
            {
                foreach (var parent in parents)
                {
                    CheckPath(parent);
                    // Attributes alone do not participate in directory sharing checks.
                    const uint listDirectory = 1, readAttributes = 0x80, openExisting = 3, backupSemantics = 0x02000000, openReparse = 0x00200000;
                    var handle = CreateFileW(parent, listDirectory | readAttributes, FileShare.Read, IntPtr.Zero,
                        openExisting, backupSemantics | openReparse, IntPtr.Zero);
                    _directories.Add(handle);
                    if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                        ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        throw new IOException("无法核实工作区目录。");
                }
            }
            catch { Dispose(); throw; }
        }

        internal void Publish(Dictionary<string, ReplayBlob> files)
        {
            foreach (var (leaf, blob) in files)
            {
                var temporary = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
                const uint readWriteDelete = 0xC0010000, createNew = 1, openReparse = 0x00200000;
                var handle = CreateFileW(temporary, readWriteDelete, FileShare.None, IntPtr.Zero, createNew, openReparse, IntPtr.Zero);
                if (handle.IsInvalid) { handle.Dispose(); throw new IOException(); }
                FileStream file;
                try { file = new FileStream(handle, FileAccess.ReadWrite); }
                catch { handle.Dispose(); throw; }
                try
                {
                    var id = ProxyFileId(file);
                    file.Write(blob.Bytes);
                    file.Flush(true);
                    var evidence = ProxySettingsJournal.Evidence.Capture(file);
                    if (evidence.Id != id || evidence.Digest != blob.Digest) throw new InvalidDataException();
                    _pins.Add((file, evidence, leaf));
                }
                catch
                {
                    // The temp never left our exclusive CreateNew handle. An uncertain
                    // (e.g. hard-linked) identity still prevents compensation.
                    using (file)
                    {
                        _ = ProxyFileId(file);
                        ProxySettingsJournal.Complete(file);
                    }
                    throw;
                }
            }
            foreach (var pin in _pins)
            {
                ProxySettingsJournal.Rename(pin.File, Path.Combine(_directory, pin.Leaf), replacePinnedConfig: false);
                if (ProxySettingsJournal.Evidence.Capture(pin.File) != pin.Identity) throw new IOException();
            }
        }

        internal void Rollback()
        {
            // Never unlink by name. A single uncertain identity retains the whole set.
            if (_pins.Any(p => ProxySettingsJournal.Evidence.Capture(p.File) != p.Identity)) return;
            for (var i = _pins.Count - 1; i >= 0; --i) ProxySettingsJournal.Complete(_pins[i].File);
        }

        public void Dispose()
        {
            foreach (var pin in _pins) pin.File.Dispose();
            for (var i = _directories.Count - 1; i >= 0; --i) _directories[i].Dispose();
        }
    }
}
