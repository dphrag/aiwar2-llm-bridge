using System;
using Arcen.AIW2.Core;
using Arcen.Universal;

namespace LLMBridge
{
    // The bridge needs one call on Unity's main thread to create its GameObject; after that its
    // Update() runs every frame, paused or not. No single game hook is guaranteed to be both
    // main-thread and after mods are loaded, so several are registered and the first one that
    // works wins (BridgeBehaviour.EnsureCreated logs which).

    /// <summary>Code hooks: see ExternalCodeHookHandler/LLMBridge.xml.</summary>
    public sealed class BridgeHook_Init : IArcenExternalCodeHookHandler
    {
        public void HandleExternalHook( object MainObject, object SecondaryObject, object[] AdditionalObjects, ArcenExternalCodeHook Hook, ArcenSimContextBase Context )
        {
            try { BridgeBehaviour.EnsureCreated( "hook " + ( Hook == null ? "?" : Hook.InternalName ) ); }
            catch ( Exception e ) { BridgeBehaviour.Log( "init failed: " + e ); }
        }
    }

    /// <summary>
    /// World-level hooks (ExternalWorldBaseInfo/LLMBridge.xml). Per-sim-step and per-second run on
    /// the main thread while the game is unpaused; special events (settings or galaxy options
    /// opened/saved) also run on the main thread while paused. Stores nothing in save files.
    /// </summary>
    public sealed class BridgeWorldInfo : ExternalWorldBaseInfo
    {
        public override bool IsUltraFrequentSyncedInMultiplayer => false;
        public override string GetIdentifierForErrorMessages() => "LLMBridgeWorldInfo";
        public override bool GetShouldIBeInUse() => true;

        public override void SerializeTo( SerMetaData MetaData, ArcenSerializationBuffer Buffer, SerializationCommandType SerializationCmdType ) { }
        public override void DeserializeIntoSelf( SerMetaData MetaData, ArcenDeserializationBuffer Buffer, SerializationCommandType SerializationCmdType ) { }

        protected override void DoPerSimStepLogic_OnMainThreadAndPartOfSim_ClientAndHost( ArcenClientOrHostSimContextCore Context )
        {
            if ( BridgeBehaviour.Instance == null ) BridgeBehaviour.EnsureCreated( "world sim step" );
        }

        protected override void DoPerSecondLogic_OnMainThreadAndPartOfSim_ClientAndHost( ArcenClientOrHostSimContextCore Context )
        {
            if ( BridgeBehaviour.Instance == null ) BridgeBehaviour.EnsureCreated( "world per-second" );
        }

        public override void DoOnSpecialEvent_OnMainThread_ClientOrHost( SpecialEventType EventType, ArcenClientOrHostSimContextCore Context )
        {
            if ( BridgeBehaviour.Instance == null ) BridgeBehaviour.EnsureCreated( "world event " + EventType );
        }

        public override void DoPerSecondNonSimNotificationUpdates_OnBackgroundNonSimThread_NonBlocking_ClientOrHost( ArcenClientOrHostSimContextCore Context ) { }

        public override void ClearAllMyDataForQuitToMainMenuOrBeforeNewMap() { }
    }
}
