using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;

namespace WinNTDE
{
    internal sealed class WinNTDERelease
    {
        private const string Latest = "https://api.github.com/repos/reignstudios/WinNTDE/releases/latest";
        private const string Downloads = "https://github.com/reignstudios/WinNTDE/releases/download/";
        private const int MaxArchive = 32 * 1024 * 1024;

        [DataContract]
        private sealed class Release
        {
            [DataMember(Name = "tag_name", IsRequired = true)] internal string Tag { get; set; }
            [DataMember(Name = "prerelease")] internal bool Prerelease { get; set; }
            [DataMember(Name = "draft")] internal bool Draft { get; set; }
            [DataMember(Name = "assets")] internal Asset[] Assets { get; set; }
        }

        [DataContract]
        private sealed class Asset
        {
            [DataMember(Name = "name")] internal string Name { get; set; }
            [DataMember(Name = "state")] internal string State { get; set; }
            [DataMember(Name = "size")] internal long Size { get; set; }
            [DataMember(Name = "digest")] internal string Digest { get; set; }
        }

        internal Version Version { get; private set; }
        internal string Hash { get; private set; }
        private Uri download;
        private long size;

        internal static WinNTDERelease Check()
        {
            // Older Framework defaults can omit TLS 1.2. Keep system defaults on newer runtimes.
            if (ServicePointManager.SecurityProtocol != 0)
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            using (var data = new MemoryStream())
            {
                Fetch(new Uri(Latest), data, 1024 * 1024);
                data.Position = 0;
                return Read(data, typeof(App).Assembly.GetName().Version);
            }
        }

        internal static WinNTDERelease Read(Stream data, Version installed)
        {
            var release = (Release)new DataContractJsonSerializer(typeof(Release)).ReadObject(data);
            Version parsed;
            if (release == null || string.IsNullOrEmpty(release.Tag) ||
                !Version.TryParse(release.Tag.TrimStart('v', 'V'), out parsed) || parsed.Build < 0)
                throw new InvalidDataException("The GitHub release has an unrecognized version tag.");
            var version = new Version(parsed.Major, parsed.Minor, parsed.Build, Math.Max(0, parsed.Revision));
            if (release.Draft || release.Prerelease || version <= installed) return null;

            // Select the uploaded distribution, never GitHub's source-code zipball.
            var assets = (release.Assets ?? new Asset[0]).Where(a => a != null && a.State == "uploaded" &&
                a.Name != null && a.Name.StartsWith("WinNTDE", StringComparison.OrdinalIgnoreCase) &&
                a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && a.Name == Path.GetFileName(a.Name)).ToArray();
            if (assets.Length != 1)
                throw new InvalidDataException("Release " + release.Tag + " needs a single WinNTDE ZIP asset.");
            var asset = assets[0];
            if (asset.Size <= 0 || asset.Size > MaxArchive || asset.Digest == null || asset.Digest.Length != 71 ||
                !asset.Digest.StartsWith("sha256:", StringComparison.Ordinal) || !asset.Digest.Skip(7).All(Uri.IsHexDigit))
                throw new InvalidDataException("The release ZIP has no valid size or SHA-256 digest.");
            return new WinNTDERelease
            {
                Version = version, Hash = asset.Digest.Substring(7), size = asset.Size,
                download = new Uri(Downloads + Uri.EscapeDataString(release.Tag) + "/" + Uri.EscapeDataString(asset.Name))
            };
        }

        internal void Download(string file)
        {
            using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                Fetch(download, output, size);
                if (output.Length != size || !Matches(output, Hash))
                    throw new InvalidDataException("The downloaded ZIP does not match the GitHub release.");
            }
        }

        internal static bool Matches(Stream stream, string expected)
        {
            stream.Position = 0;
            using (var sha = SHA256.Create())
                return string.Equals(BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", ""),
                    expected, StringComparison.OrdinalIgnoreCase);
        }

        private static void Fetch(Uri address, Stream output, long limit)
        {
            for (int redirects = 0; redirects <= 4; redirects++)
            {
                if (address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort ||
                    (address.Host != "api.github.com" && address.Host != "github.com" &&
                     !address.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("GitHub returned an unexpected download location.");
                var request = (HttpWebRequest)WebRequest.Create(address);
                request.UserAgent = "WinNTDE/" + typeof(App).Assembly.GetName().Version;
                request.Accept = address.Host == "api.github.com" ? "application/vnd.github+json" : "application/octet-stream";
                request.AllowAutoRedirect = false;
                request.Timeout = request.ReadWriteTimeout = 20000;
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400)
                    {
                        address = new Uri(address, response.Headers["Location"]);
                        continue;
                    }
                    if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > limit)
                        throw new InvalidDataException("Unexpected response from GitHub.");
                    using (var input = response.GetResponseStream())
                    {
                        var buffer = new byte[32768];
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (output.Length + read > limit) throw new InvalidDataException("The response is too large.");
                            output.Write(buffer, 0, read);
                        }
                    }
                    return;
                }
            }
            throw new InvalidDataException("Too many GitHub redirects.");
        }
    }
}
