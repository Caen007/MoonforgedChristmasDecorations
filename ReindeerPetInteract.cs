using UnityEngine;

namespace Moonforged.ChristmasDecorations
{
    public class ReindeerPetInteract : MonoBehaviour, Interactable, Hoverable
    {
        private Piece piece;
        private float lastPetTime = float.NegativeInfinity;

        private void Awake()
        {
            piece = GetComponent<Piece>();
            InstallInteractionProxies();
        }

        private void Start()
        {
            if (piece == null)
                piece = GetComponent<Piece>();

            InstallInteractionProxies();
        }

        public bool Interact(Humanoid user, bool hold, bool alt)
        {
            if (hold || user == null)
                return false;

            Player player = user as Player;
            if (player == null)
                return false;

            if (Time.time - lastPetTime <= 1f)
                return false;

            lastPetTime = Time.time;

            ZNetScene scene = ZNetScene.instance;
            if (scene != null)
            {
                // Spawn the hearts and deer sound at the reindeer, without a parent.
                GameObject hearts = scene.GetPrefab("vfx_boar_love");
                if (hearts != null)
                    Instantiate(hearts, transform.position, transform.rotation);

                GameObject deerSound = scene.GetPrefab("sfx_deer_idle");
                if (deerSound != null)
                    Instantiate(deerSound, transform.position, transform.rotation);
            }

            player.Message(MessageHud.MessageType.Center, "The reindeer is happy!");
            return true;
        }

        public bool UseItem(Humanoid user, ItemDrop.ItemData item)
        {
            return false;
        }

        public string GetHoverName()
        {
            if (piece == null)
                piece = GetComponent<Piece>();

            return piece != null && !string.IsNullOrWhiteSpace(piece.m_name)
                ? piece.m_name
                : "Santa's Reindeer";
        }

        public float GetHoverOffset()
        {
            return 0f;
        }

        public string GetHoverText()
        {
            return GetHoverName() + "\n[<color=yellow><b>E</b></color>] Pet";
        }

        private void InstallInteractionProxies()
        {
            Collider[] colliders = GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                Collider collider = colliders[i];
                if (collider == null || collider.gameObject == gameObject)
                    continue;

                ReindeerPetInteractionProxy proxy =
                    collider.GetComponent<ReindeerPetInteractionProxy>() ??
                    collider.gameObject.AddComponent<ReindeerPetInteractionProxy>();
                proxy.Configure(this);
            }
        }
    }

    public class ReindeerPetInteractionProxy : MonoBehaviour, Interactable, Hoverable
    {
        private ReindeerPetInteract target;

        public void Configure(ReindeerPetInteract reindeer)
        {
            target = reindeer;
        }

        private void Awake()
        {
            if (target == null)
                target = GetComponentInParent<ReindeerPetInteract>();
        }

        public bool Interact(Humanoid user, bool hold, bool alt)
        {
            return target != null && target.Interact(user, hold, alt);
        }

        public bool UseItem(Humanoid user, ItemDrop.ItemData item)
        {
            return target != null && target.UseItem(user, item);
        }

        public string GetHoverName()
        {
            return target != null ? target.GetHoverName() : "Santa's Reindeer";
        }

        public float GetHoverOffset()
        {
            return 0f;
        }

        public string GetHoverText()
        {
            return target != null ? target.GetHoverText() : "";
        }
    }
}
