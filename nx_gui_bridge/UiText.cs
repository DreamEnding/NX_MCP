using System;
using System.IO;

namespace NxMcp.GuiBridge
{
    internal static class UiText
    {
        internal static bool English { get; private set; }

        internal static string Pick(string chinese, string english)
        {
            return English ? english : chinese;
        }

        internal static void Load(string path)
        {
            English = false;
            try { English = File.ReadAllText(path).Trim() == "en"; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static bool Switch(string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, Pick("en", "zh"));
                English = !English;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}
