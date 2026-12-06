#if PUCK_B1551
using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace PuckReplayMod
{
    // B1551 only. B1551 calculates the mouse and game-input state again each frame from the
    // registered UIViews (UIManager.RefreshUIState) and overwrites any other value, so the old
    // GlobalStateManager.SetUIState call has no effect. This empty view is how the Replay manager
    // and the playback controls ask for the mouse on that build: it is "visible", and so captures
    // input, while the mod wants the mouse.
    //
    // It also takes the game's cancel (pause key) while the Replay manager is open, which on older
    // builds a patch on UIManager.OnPauseActionPerformed did.
    //
    // Its element is an empty placeholder, so the game's show and hide of the view never touch the
    // mod's own UI.
    public class ReplayModInputView : UIView
    {
        private const string PlaceholderName = "PuckReplayModInputCapture";

        private static ReplayModInputView instance;
        private static bool wantsMouse;
        private static Func<bool> cancelHandler;

        protected override bool ShouldBeVisible
        {
            get { return wantsMouse; }
        }

        public override void Awake()
        {
            this.InputCapture = UIInputCapture.WhileVisible;
            base.Awake();
        }

        public static void SetWantsMouse(bool value)
        {
            wantsMouse = value;
            if (value)
            {
                EnsureRegistered();
            }
        }

        // Called on the game's cancel. Return true when the mod used it.
        public static void SetCancelHandler(Func<bool> handler)
        {
            cancelHandler = handler;
            if (handler != null)
            {
                EnsureRegistered();
            }
        }

        public static void Shutdown()
        {
            wantsMouse = false;
            cancelHandler = null;
            if (instance == null)
            {
                return;
            }

            UIManager.UnregisterView(instance);
            UnityEngine.Object.Destroy(instance.gameObject);
            instance = null;
        }

        private static void EnsureRegistered()
        {
            if (instance != null)
            {
                return;
            }

            GameObject host = new GameObject("PuckReplayModInputView");
            UnityEngine.Object.DontDestroyOnLoad(host);
            instance = host.AddComponent<ReplayModInputView>();
            UIManager.RegisterView(instance);
        }

        protected override VisualElement ResolveView(VisualElement root)
        {
            VisualElement placeholder = root.Q(PlaceholderName);
            if (placeholder != null)
            {
                return placeholder;
            }

            placeholder = new VisualElement
            {
                name = PlaceholderName,
                pickingMode = PickingMode.Ignore
            };
            placeholder.style.position = Position.Absolute;
            placeholder.style.width = 0f;
            placeholder.style.height = 0f;
            root.Add(placeholder);
            return placeholder;
        }

        protected override bool HandleCancel()
        {
            Func<bool> handler = cancelHandler;
            if (handler == null)
            {
                return false;
            }

            try
            {
                return handler();
            }
            catch (Exception exception)
            {
                ReplayModLog.Warning("Replay manager cancel failed: " + exception.Message);
                return false;
            }
        }
    }
}
#endif
