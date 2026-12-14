using System;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.UI;

namespace Game.Boot
{
    public class PatchFlow : MonoBehaviour
    {
        [SerializeField] Slider progressBar;

        public async UniTask RunAsync(CancellationToken ct)
        {
            // Show the lobby background while we patch.
            var bg = await Addressables.InstantiateAsync("ui/lobby_background").WithCancellation(ct);

            var check = Addressables.CheckForCatalogUpdates();
            await check.WithCancellation(ct);
            if (check.Result.Count > 0)
            {
                await Addressables.UpdateCatalogs(check.Result).WithCancellation(ct);
            }

            var size = await Addressables.GetDownloadSizeAsync("preload").WithCancellation(ct);
            if (size == 0)
            {
                progressBar.value = 1f;
                return; // everything is already loaded
            }

            var download = Addressables.DownloadDependenciesAsync("preload", true);
            var progress = Progress.Create<float>(p => progressBar.value = p);
            try
            {
                await download.ToUniTask(progress).Timeout(TimeSpan.FromSeconds(60));
            }
            catch (TimeoutException)
            {
                Debug.LogWarning("download timed out, retrying");
                await RunAsync(ct);
                return;
            }

            progressBar.value = download.PercentComplete;
            Destroy(bg);
        }

        public void OnCancelClicked(CancellationTokenSource cts)
        {
            cts.Cancel(); // stop the download so we do not waste the player's mobile data
        }
    }
}
