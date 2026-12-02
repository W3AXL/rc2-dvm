using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using YamlDotNet.Core.Tokens;
using YamlDotNet.Serialization;

using fnecore.P25.KMM;

namespace rc2_dvm
{
    public class KeyEntry
    {
        public ushort KeyId { get; set; }
        public byte AlgId { get; set; }
        public string? Key { get; set; }

        /// <summary>
        /// Gets the contents of the Key property as a byte[]
        /// </summary>
        public byte[] KeyBytes => string.IsNullOrEmpty(Key) ? [] : StringToByteArray(Key);

        /// <summary>
        /// Returns a key item in the FNECore key format
        /// </summary>
        /// <returns></returns>
        public KeyItem GetKeyItem()
        {
            var keyItem = new KeyItem();
            keyItem.KeyId = KeyId;
            keyItem.KeyFormat = AlgId;
            keyItem.SetKey(KeyBytes, (uint)KeyBytes.Length);
            return keyItem;
        }

        private static byte[] StringToByteArray(string hex)
        {
            return Enumerable.Range(0, hex.Length)
                .Where(x => x % 2 == 0)
                .Select(x => Convert.ToByte(hex.Substring(x, 2), 16))
                .ToArray();
        }
    }

    public class KeyContainer : IDisposable
    {
        /// <summary>
        /// Keys in this container (legacy plaintext YAML key file)
        /// </summary>
        public List<KeyEntry> Keys { get; set; } = [];

        // Keys from an unlocked EKC container, if one was loaded
        private EkcKeyStore? ekc;

        /// <summary>
        /// Total number of keys available from this container
        /// </summary>
        [YamlIgnore]
        public int Count => Keys.Count + (ekc?.Count ?? 0);

        /// <summary>
        /// Number of keys in the EKC container that were skipped (wrapping keys, unsupported algorithms)
        /// </summary>
        [YamlIgnore]
        public int EkcSkippedKeys => ekc?.SkippedKeys ?? 0;

        /// <summary>
        /// Unlock and load an encrypted EKC container. Throws on a bad password, bad file, or unsupported container
        /// </summary>
        public void LoadEkc(string path, string password)
        {
            EkcKeyStore opened = EkcKeyStore.Open(path, password);
            ekc?.Dispose();
            ekc = opened;
        }

        /// <summary>
        /// Return a key in the key container by its key ID, in the FNECore format
        /// </summary>
        /// <param name="algId">algorithm ID the key must have, or 0 to match on key ID alone</param>
        /// <returns>KeyItem, or null if not found</returns>
        public KeyItem? GetKeyById(ushort keyId, byte algId = 0)
        {
            // EKC container first, it matches on algorithm and key ID
            if (ekc != null)
            {
                byte[]? material = null;
                byte foundAlg = algId;
                bool found = algId != 0 ? ekc.TryGetKey(algId, keyId, out material) : ekc.TryGetKeyById(keyId, out foundAlg, out material);
                if (found)
                {
                    KeyItem keyItem = new KeyItem();
                    keyItem.KeyId = keyId;
                    keyItem.KeyFormat = foundAlg;
                    keyItem.SetKey(material, (uint)material.Length);
                    return keyItem;
                }
            }

            // Then the legacy YAML keys
            KeyEntry? key = Keys.FirstOrDefault(k => k.KeyId == keyId && (algId == 0 || k.AlgId == algId));
            if (key != null)
                return key.GetKeyItem();
            else
                return null;
        }

        /// <summary>
        /// Zero and release all EKC key material
        /// </summary>
        public void Dispose()
        {
            ekc?.Dispose();
            ekc = null;
        }
    }
}
