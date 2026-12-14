using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.UI;

namespace Game.UI
{
    public class IconLoader : MonoBehaviour
    {
        [SerializeField] Image image;
        [SerializeField] string iconKey;

        async void OnEnable()
        {
            image.enabled = false;
            var sprite = await Addressables.LoadAssetAsync<Sprite>(iconKey)
                .WithCancellation(destroyCancellationToken);
            image.sprite = sprite;
            image.enabled = true;
        }

        public void SetKey(string key)
        {
            iconKey = key;
            if (isActiveAndEnabled) OnEnable();
        }

        void OnDestroy()
        {
            if (image.sprite != null) Addressables.Release(image.sprite);
        }
    }
}
