using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;

namespace WinNTDE
{
    internal static class UpdatePackage
    {
        // Install the shell last. Keep ClickOnce metadata and any unrelated files intact.
        internal const string Shell = "WinNTDE.exe";
        internal static readonly string[] Files =
            { "AutoHDR.exe", "LogoIcon.ico", "WinNTDE.Activator.exe", "WinNTDE.Activator.Launcher.exe", Shell };

        internal static string[] Extract(string archive, string hash, Version version, string target, string stage)
        {
            var files = Files.Where(name => name == Shell || File.Exists(Path.Combine(target, name))).ToArray();
            using (var input = File.OpenRead(archive))
            using (var reader = new BinaryReader(input))
            {
                if (!WinNTDERelease.Matches(input, hash)) throw new InvalidDataException("The ZIP checksum changed.");
                ReadDeployFiles(reader, files, stage);
            }
            var assembly = AssemblyName.GetAssemblyName(Path.Combine(stage, Shell));
            if (assembly.Name != "WinNTDE" || assembly.Version != version)
                throw new InvalidDataException("WinNTDE.exe does not match the release tag. Check the assembly version.");
            return files;
        }

        // Framework 4.0 predates ZipArchive. Read only the bounded, single-disk ZIPs produced by
        // the publish workflow. Use central directory sizes so data descriptors are supported.
        private static void ReadDeployFiles(BinaryReader reader, string[] files, string stage)
        {
            var input = reader.BaseStream;
            input.Position = input.Length - 22;
            if (reader.ReadUInt32() != 0x06054b50 || reader.ReadUInt32() != 0)
                throw new InvalidDataException("Expected a single, unannotated release ZIP.");
            int count = reader.ReadUInt16();
            if (count > 1024 || reader.ReadUInt16() != count) throw new InvalidDataException("Invalid ZIP directory.");
            uint directorySize = reader.ReadUInt32(), directory = reader.ReadUInt32();
            if ((long)directory + directorySize != input.Length - 22) throw new InvalidDataException("Invalid ZIP size.");
            input.Position = directory;
            var remaining = new HashSet<string>(files);
            string folder = null;
            for (int i = 0; i < count; i++)
            {
                if (reader.ReadUInt32() != 0x02014b50) throw new InvalidDataException("Invalid ZIP entry.");
                input.Position += 4;
                int flags = reader.ReadUInt16(), method = reader.ReadUInt16();
                input.Position += 8;
                uint compressed = reader.ReadUInt32(), size = reader.ReadUInt32();
                int nameLength = reader.ReadUInt16(), extra = reader.ReadUInt16(), comment = reader.ReadUInt16();
                input.Position += 8;
                uint offset = reader.ReadUInt32();
                string entry = Encoding.UTF8.GetString(reader.ReadBytes(nameLength)).Replace('\\', '/');
                input.Position += extra + comment;
                long next = input.Position;
                string prefix = entry.Substring(0, entry.LastIndexOf('/') + 1);
                // No archive-supplied path is ever used to create a file.
                string file = files.FirstOrDefault(name => entry == prefix + name + ".deploy");
                if (file == null) continue;
                if (!remaining.Remove(file) || (folder != null && folder != prefix))
                    throw new InvalidDataException("The ZIP contains more than one application folder.");
                folder = prefix;
                if ((flags & 1) != 0 || (method != 0 && method != 8) || size == 0 || size > 32 * 1024 * 1024)
                    throw new InvalidDataException("Unsupported ZIP entry for " + file + ".");
                input.Position = offset;
                if (reader.ReadUInt32() != 0x04034b50) throw new InvalidDataException("Missing ZIP header.");
                input.Position += 22;
                int localName = reader.ReadUInt16(), localExtra = reader.ReadUInt16();
                input.Position += localName + localExtra;
                if (input.Position + compressed > directory) throw new InvalidDataException("Truncated ZIP entry.");
                using (var bytes = new MemoryStream(reader.ReadBytes((int)compressed), false))
                using (var source = method == 0 ? (Stream)bytes : new DeflateStream(bytes, CompressionMode.Decompress))
                using (var output = new FileStream(Path.Combine(stage, file), FileMode.CreateNew, FileAccess.Write))
                {
                    var buffer = new byte[32768];
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (output.Length + read > size) throw new InvalidDataException("Excess data for " + file + ".");
                        output.Write(buffer, 0, read);
                    }
                    if (output.Length != size) throw new InvalidDataException("Incomplete file " + file + ".");
                }
                input.Position = next;
            }
            if (remaining.Count != 0)
                throw new InvalidDataException("Missing " + remaining.First() + ".deploy in the release ZIP.");
        }
    }
}
