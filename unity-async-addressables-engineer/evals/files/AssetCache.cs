using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.AddressableAssets;

namespace Game.Assets
{
    public static class AssetCache
    {
        static readonly Dictionary<string, UniTask<UnityEngine.Object>> s_tasks =
            new Dictionary<string, UniTask<UnityEngine.Object>>();

        public static async UniTask<T> GetAsync<T>(string key, CancellationToken ct) where T : UnityEngine.Object
        {
            if (!s_tasks.TryGetValue(key, out var task))
            {
                task = LoadAsync<T>(key);
                s_tasks[key] = task;
            }

            try
            {
                var asset = await task.AttachExternalCancellation(ct).Timeout(TimeSpan.FromSeconds(10));
                return (T)asset;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"load failed: {key} {e.Message}");
                return null;
            }
        }

        static async UniTask<UnityEngine.Object> LoadAsync<T>(string key) where T : UnityEngine.Object
        {
            return await Addressables.LoadAssetAsync<T>(key);
        }

        public static void Unload(string key)
        {
            if (s_tasks.TryGetValue(key, out var task))
            {
                Addressables.Release(task.GetAwaiter().GetResult());
                s_tasks.Remove(key);
            }
        }

        public static async UniTask PreloadAsync(IEnumerable<string> keys, CancellationToken ct)
        {
            var tasks = new List<UniTask<GameObject>>();
            foreach (var key in keys) tasks.Add(GetAsync<GameObject>(key, ct));
            await UniTask.WhenAll(tasks);
        }
    }
}
