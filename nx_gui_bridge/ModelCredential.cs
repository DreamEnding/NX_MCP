using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NxMcp.GuiBridge
{
    internal static class ModelCredential
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Credential
        {
            internal uint Flags, Type;
            internal string TargetName, Comment;
            internal System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            internal uint BlobSize;
            internal IntPtr Blob;
            internal uint Persist, AttributeCount;
            internal IntPtr Attributes;
            internal string TargetAlias, UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWrite(ref Credential credential, uint flags);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredDelete(string target, uint type, uint flags);
        [DllImport("advapi32.dll")]
        private static extern void CredFree(IntPtr credential);

        internal static string Target(string address, string model)
        {
            Uri url;
            if (!Uri.TryCreate(address, UriKind.Absolute, out url) || string.IsNullOrEmpty(url.Host) ||
                !(url.Scheme == "https" || (url.Scheme == "http" && url.IsLoopback)) ||
                url.UserInfo != "" || url.Query != "" || url.Fragment != "" || string.IsNullOrWhiteSpace(model))
                throw new ArgumentException(UiText.Pick("请检查服务地址和模型名。", "Check the service URL and model name."));
            using (var hash = SHA256.Create())
                return "NX_MCP/Copilot/" + BitConverter.ToString(
                    hash.ComputeHash(Encoding.UTF8.GetBytes(address + "\n" + model))).Replace("-", "");
        }

        internal static void Save(string target, string key)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > 1024 || key.IndexOf('\0') >= 0)
                throw new ArgumentException(UiText.Pick("请填写有效密钥。", "Enter a valid key."));
            IntPtr blob = Marshal.StringToCoTaskMemUni(key);
            try
            {
                var item = new Credential { Type = 1, Persist = 2, UserName = "NX MCP Copilot",
                    TargetName = target, Blob = blob, BlobSize = (uint)key.Length * 2 };
                if (!CredWrite(ref item, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
        }

        internal static string Read(string target)
        {
            IntPtr pointer;
            if (!CredRead(target, 1, 0, out pointer)) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var item = (Credential)Marshal.PtrToStructure(pointer, typeof(Credential));
                if (item.Blob == IntPtr.Zero || item.BlobSize == 0 || item.BlobSize > 2048 || item.BlobSize % 2 != 0)
                    throw new InvalidOperationException("Invalid Copilot credential");
                return Marshal.PtrToStringUni(item.Blob, (int)item.BlobSize / 2);
            }
            finally { CredFree(pointer); }
        }

        internal static void Delete(string target)
        {
            if (!CredDelete(target, 1, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }
}
