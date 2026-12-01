using System;

namespace AgriNexus.Services
{
    public enum GlobalSyncState
    {
        Synced,
        Syncing,
        Offline
    }

    public class SyncStateService
    {
        private readonly object _lock = new();

        public GlobalSyncState CurrentState { get; private set; } = GlobalSyncState.Offline;
        public string StatusText { get; private set; } = "Offline Mode";

        public event Action? OnChange;

        public void SetSyncing(string label = "Syncing...")
        {
            UpdateState(GlobalSyncState.Syncing, label);
        }

        public void SetSynced(string label = "Cloud Synced")
        {
            UpdateState(GlobalSyncState.Synced, label);
        }

        public void SetOffline(string label = "Offline Mode")
        {
            UpdateState(GlobalSyncState.Offline, label);
        }

        private void UpdateState(GlobalSyncState newState, string newLabel)
        {
            bool changed;
            lock (_lock)
            {
                changed = CurrentState != newState || !string.Equals(StatusText, newLabel, StringComparison.Ordinal);
                if (changed)
                {
                    CurrentState = newState;
                    StatusText = newLabel;
                }
            }

            if (changed)
            {
                OnChange?.Invoke();
            }
        }
    }
}