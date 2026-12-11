using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace LetMeIn
{
    class UpdateInfo
    {
        public Version Version;
        public string ExeUrl;
        public string ShaUrl;
    }

    // Checks GitHub Releases for a newer LetMeIn.exe, downloads it, verifies the
    // SHA-256 that is published next to it, and swaps it in place.
    static class Updater
    {
        const string Repo = "swizes/LetMeIn";
        const string DownloadPrefix = "https://github.com/" + Repo + "/releases/download/";

        static Updater()
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
        }

        static WebClient NewClient()
        {
            WebClient wc = new WebClient();
            wc.Headers["User-Agent"] = "LetMeIn";
            return wc;
        }

        // The latest published release, or null when it has no usable assets.
        // Throws when GitHub cannot be reached (or the repo has no public release).
        public static UpdateInfo CheckLatest()
        {
            string json;
            using (WebClient wc = NewClient())
                json = wc.DownloadString("https://api.github.com/repos/" + Repo + "/releases/latest");

            Match tag = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"v?(\\d+\\.\\d+\\.\\d+)\"");
            string prefix = Regex.Escape(DownloadPrefix);
            Match exe = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"(" + prefix + "[^\"]*/LetMeIn\\.exe)\"");
            Match sha = Regex.Match(json, "\"browser_download_url\"\\s*:\\s*\"(" + prefix + "[^\"]*/LetMeIn\\.exe\\.sha256)\"");
            if (!tag.Success || !exe.Success || !sha.Success) return null;

            UpdateInfo u = new UpdateInfo();
            u.Version = new Version(tag.Groups[1].Value);
            u.ExeUrl = exe.Groups[1].Value;
            u.ShaUrl = sha.Groups[1].Value;
            return u;
        }

        // Downloads the new exe next to exePath ("<exe>.new") and checks its SHA-256.
        // Files fetched by WebClient carry no "downloaded from the internet" mark,
        // so Windows SmartScreen does not prompt for updates.
        public static string DownloadVerified(UpdateInfo u, string exePath)
        {
            string path = exePath + ".new";
            string expected;
            using (WebClient wc = NewClient())
            {
                wc.DownloadFile(u.ExeUrl, path);
                expected = wc.DownloadString(u.ShaUrl).Trim().Split(' ', '\t', '\r', '\n')[0].ToLowerInvariant();
            }

            string actual;
            using (SHA256 h = SHA256.Create())
            using (FileStream fs = File.OpenRead(path))
                actual = BitConverter.ToString(h.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();

            if (actual != expected)
            {
                File.Delete(path);
                throw new Exception("Checksum mismatch. The download was discarded.");
            }
            return path;
        }

        // A running exe can be renamed but not overwritten: move it to "<exe>.old",
        // put the new one in its place and start it. The new copy deletes the .old file.
        public static void SwapAndStart(string exePath, string newPath, string args)
        {
            string old = exePath + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(exePath, old);
            try
            {
                File.Move(newPath, exePath);
                ProcessStartInfo psi = new ProcessStartInfo(exePath, args);
                psi.UseShellExecute = false;
                Process.Start(psi);
            }
            catch
            {
                // Roll back so the user is never left without a working exe.
                try { if (File.Exists(exePath)) File.Delete(exePath); File.Move(old, exePath); } catch { }
                throw;
            }
        }
    }
}
