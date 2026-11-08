using Controllers;                  // InputSourceIdentifier - a per-machine id, used to address replies
using Kitchen;
using Kitchen.Serialisation;      // MessagePackUtility: the game's own serialiser, used to test whether mod payloads can travel
using KitchenMods;
using MessagePack;
using Platforms;                  // NetworkedPlayState + its IsOwnGame() extension (PlatformSettings.dll)
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace PlateUpTool_Integration
{
    // ================================================================================================
    // PUT_Net - the client <-> host half of PlateUpTool.
    //
    // PlateUp is host authoritative and the client's copy of the world is deliberately almost empty:
    // everything PUT_Exporter reads (SLayout, CLayoutRoomTile, CLayoutOccupant, ...) and everything it
    // writes lives in GameSetupMode.Server systems which simply do not exist in a client world, and
    // AddNewViews (the system that turns CRequiresView into a real view) is Server-only as well.
    //
    // So the split is: the host does all the layout work, the client only asks and then acts on the
    // answer locally.  The pipe is the game's own view/response channel:
    //
    //   client  PUT_Menu -> PUT_Net.RequestExport/RequestImport -> PUT_NetView.Outbox
    //           -> LocalViewRouter.Update -> HasStateUpdate -> ResponseUpdateCommand -> NetworkRouter
    //   host    PerformCommandRouter -> PUT_NetSystem.HandleStateUpdate (IHandleStateUpdates)
    //           -> PUT_Exporter (all the real work, unchanged)
    //           -> PUT_NetSystem.SendUpdate(PUT_ViewData) -> SplitRouter -> every client
    //   client  LocalViewRouter -> PUT_NetView.UpdateData -> PUT_Net.HandleReply
    //           -> Application.OpenURL (export) / a message in the menu (import)
    //
    // Host and single player never touch the wire: their requests go straight into PUT_Exporter and
    // the reply is acted on in process, so existing behaviour is unchanged.
    //
    // Where both halves of that pipe come from: PUT_NetSystem.RegisterNetViewType (run from the mod's
    // OnPostActivate, so on every machine) hands KitchenLib one tuple - our view type id, the marker
    // component and this file's view class - through ViewUtils.RegisterView.  KitchenLib then does the
    // rest on each side: its ViewCreator system keeps the marker entity asking for the view, and its
    // LocalViewRouter.GetPrefab prefix answers "what object belongs to this view type" with an empty
    // GameObject carrying PUT_NetView, which is what LocalViewRouter instantiates on every machine that
    // has the mod and has been told the view exists (in practice: the host, plus its clients).
    //
    // One-sided installs (the important safety part):
    //   * host without the mod  - a client's view object only appears when the host has created the view
    //     entity and broadcast CreateView, so a client finds PUT_NetView.Active == null and gets a clear
    //     "the host needs PlateUpTool" message instead of a silent failure.  Anything that nevertheless
    //     got sent is answered by the reply timeout.
    //   * client without the mod - nothing exists on that client.  The host's CreateView broadcast
    //     makes the vanilla client log "Failed to instantiate ..." inside LocalViewRouter.CreateNewView,
    //     which catches it: log noise only, and that player simply sees no buttons.
    //
    // Packing the payloads: the game's IViewData / IResponseData serialisers are closed generated tables
    // that write nil for mod types, so both machines need KitchenPlatePatch, like every other KitchenLib
    // mod with a networked view.  PlateUpTool uses it rather than reimplementing it, and checks that it
    // is there (PUT_Net.PayloadsAreBridged) before promising a player that anything was sent.
    // ================================================================================================

    /// Request kinds (client -> host) and reply kinds (host -> client), kept in separate value ranges
    /// so a mis-routed packet can never be mistaken for a request.
    // Public because the payload classes below are public (MessagePack reads them by reflection).
    public enum PUT_Kind
    {
        ExportRequest = 1,  // "work out the state of your room and send me the URL"
        ImportRequest = 2,  // "here is a state string, apply it to your room"

        ReplyUrl    = 11,   // Message = the full URL; the client opens it on its own machine
        ReplyNotice = 12,   // Message = progress / result text to show in the menu
        ReplyFail   = 13,   // Message = why the host could not do it

        // host -> every client, not an answer to anybody's request: "this is where my import gate stands
        // right now".  Sent when the host flips its menu switch and again every couple of seconds, which
        // is how a player who joined mid-run (or missed the moment it changed) still hears the truth.
        // See PUT_NetSystem.BroadcastImportPolicy and PUT_Menu's status line.
        ImportPolicy = 14,  // AllowClientImports = whether clients may import
    }

    /// host -> client payload.  Travels as an IViewData member of the game's EntityUpdate union.
    [Serializable]
    [MessagePackObject(false)]
    public class PUT_ViewData : IViewData, IViewData.ICheckForChanges<PUT_ViewData>
    {
        [Key(0)] public int ProtocolVersion;
        [Key(1)] public int RequesterId;   // InputSourceIdentifier.Identifier of the machine to show this on
        [Key(2)] public PUT_Kind Kind;
        [Key(3)] public string Message;    // URL or menu text

        // Only ImportPolicy uses this: the host's "clients may / may not import" switch, mirrored on each
        // client into PUT_Net.HostAllowsClientImports so its menu can say what the host currently allows.
        [Key(4)] public bool AllowClientImports;

        // Replies are events, not repeating state.  IncrementalViewSystemBase.SendUpdate skips a
        // payload that looks identical to the previous one (plan2 3.7), so without this a second reply
        // that happens to match the first would silently never be sent.
        public bool IsChangedFrom(PUT_ViewData previous) { return true; }

        public override string ToString() { return "PUT_ViewData " + Kind + " for " + RequesterId + ": " + Message; }
    }

    /// client -> host request.  Travels as an IResponseData member of ResponseUpdateCommand.
    [Serializable]
    [MessagePackObject(false)]
    public class PUT_RequestData : IResponseData
    {
        [Key(0)] public int ProtocolVersion;
        [Key(1)] public int RequesterId;   // the sender's InputSourceIdentifier.Identifier
        [Key(2)] public PUT_Kind Kind;
        [Key(3)] public int ExportOption;  // 1 = public site, 2 = localhost, 3 = dev site (see PUT_Menu)
        [Key(4)] public string State;      // ImportRequest: the encoded state string, and nothing else

        public override string ToString()
        {
            return "PUT_RequestData " + Kind + " from " + RequesterId +
                   (Kind == PUT_Kind.ImportRequest
                       ? " state length " + (State == null ? -1 : State.Length)
                       : " option " + ExportOption);
        }
    }

    /// The view object itself.  KitchenLib's ViewCreator keeps one entity asking for our view type on
    /// every machine (registered by PUT_NetSystem.RegisterNetViewType below), the host's AddNewViews
    /// turns that entity into a real ViewIdentifier and broadcasts CreateView, and every machine that
    /// also has this mod instantiates this invisible GameObject - which is what gives a client somewhere
    /// to put a request and somewhere to receive the answer.
    ///
    /// The GameObject we get instantiated is KitchenLib's own doing rather than ours: its
    /// LocalViewRouter.GetPrefab prefix (KitchenLib.Patches.LocalViewRouter_Patch) answers a request for
    /// any view type registered through ViewUtils.RegisterView with "a GameObject named after the view
    /// component, with that component added".
    public class PUT_NetView : ResponsiveObjectView<PUT_ViewData, PUT_RequestData>
    {
        // DecorOnDemand's idiom (plan2 4.10): a menu cannot reach ECS systems, but it can reach this
        // static.  On a client, it being null is exactly the "the host is not running the mod" signal.
        internal static PUT_NetView Active;

        // Requests waiting for LocalViewRouter.Update() to pick one up (the game sends one per frame).
        internal readonly Queue<PUT_RequestData> Outbox = new Queue<PUT_RequestData>();

        public override void Initialise()
        {
            base.Initialise();
            Active = this;
            PlateUpTool_Integration.TDbg("PUT_Net: net view object appeared on this machine");
        }

        public override void Remove()
        {
            if (Active == this) Active = null;
            base.Remove();
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
            if (Active == this) Active = null;
        }

        /// LocalViewRouter.Update() calls this on every machine: hand over one queued request, if any,
        /// and the game serialises it into a ResponseUpdateCommand addressed to our host system.
        public override bool HasStateUpdate(out IResponseData state)
        {
            Active = this;   // re-claim, in case a re-created view object overwrote Active
            if (Outbox.Count == 0)
            {
                state = null;
                return false;
            }
            state = Outbox.Dequeue();
            return true;
        }

        /// LocalViewRouter calls this on a client when the host's SendUpdate arrives.
        protected override void UpdateData(PUT_ViewData data)
        {
            PUT_Net.HandleReply(data);
        }
    }

    /// The marker component KitchenLib's ViewCreator keeps exactly one of (it is the "singleton" half of
    /// the ViewUtils.RegisterView call made by PUT_NetSystem.RegisterNetViewType), and which PUT_NetSystem
    /// therefore uses to find its own view entity and only that one.
    [StructLayout(LayoutKind.Sequential, Size = 1)]
    internal struct PUT_NetViewTag : IComponentData, IModComponent
    {
    }

    /// The host-side half: receives requests, drives PUT_Exporter, and sends the answer back.
    /// KitchenLib injects every IModSystem into *both* kinds of world (KitchenMods.ModPack.Inject), so
    /// this system exists on clients too - what differs is what it is allowed to do.
    public class PUT_NetSystem : ResponsiveViewSystemBase<PUT_ViewData, PUT_RequestData>, IModSystem
    {
        internal static PUT_NetSystem Instance;

        /// Our view type's id: the same mod-scoped number BaseMod.AddViewType used to mint - KitchenLib
        /// hashing "MOD_ID:net" - only asked for directly, which is what lets ViewUtils.RegisterView stand
        /// on its own.  Going through MOD_ID means it cannot land on a vanilla ViewType (the game's enum
        /// stops at 70) or on another mod's view, and going through a constant string means the host and
        /// every client independently work out the same number, which is the only way the host's
        /// CreateView broadcast can find our view on a client that never saw the request.
        internal static readonly ViewType NetViewId =
            (ViewType)KitchenLib.Utils.StringUtils.GetInt32HashCode(PlateUpTool_Integration.MOD_ID + ":net");

        // KitchenLib's registration table is static, and it is a Dictionary.Add, so a second call with the
        // same id throws.  The mod can be activated more than once per session (two installs of it, a
        // reload), hence the flag: the registration below is asked for once.
        internal static bool HaveNetViewType;

        /// The entire KitchenLib side of the view, in one call.  ViewUtils.RegisterView records
        /// (NetViewId, PUT_NetViewTag, PUT_NetView); KitchenLib's ViewCreator system then keeps exactly one
        /// entity carrying the marker component with a CRequiresView for NetViewId (plus CDoNotPersist and
        /// CPersistThroughSceneChanges, so it is still there after a scene change); and KitchenLib's own
        /// LocalViewRouter.GetPrefab prefix builds the GameObject that the game instantiates for that id on
        /// every machine with this mod.
        ///
        /// KitchenLib builds the prefab itself for everything in its table -  A view component is
        /// enough: KitchenLib makes the GameObject and adds PUT_NetView to it, and the game requires a view
        /// prefab to have an IObjectView component, which GenericObjectView (our base class) supplies.
        ///
        /// False means the view type was refused: nothing else can be done at activation time, and a client
        /// asking for Export/Import then gets the "the host needs PlateUpTool" message rather than a crash.
        internal static bool RegisterNetViewType()
        {
            if (HaveNetViewType) return true;
            HaveNetViewType = true;

            try
            {
                KitchenLib.Utils.ViewUtils.RegisterView(
                    NetViewId, typeof(PUT_NetViewTag), typeof(PUT_NetView), ViewMode.Screen, Vector3.zero);
                return true;
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TWarn("PUT_Net: KitchenLib would not take our view type: " + ex.Message);
                return false;
            }
        }

        private EntityQuery _viewLinks;
        private ViewIdentifier _viewId;
        private bool _haveViewId;

        // ---- the host's import gate (PUT_Menu's "Import from clients" switch) ----------------------
        // False (the default, and what every load starts at - it is deliberately never saved) means only
        // the machine running this world may import: a client's ImportRequest is answered with a refusal
        // instead of being applied.  Export is never gated, for anybody.
        //
        // It lives on the system instance rather than in a static because the game recreates every system
        // for every world, so a new game, a re-host or a save-and-load lands back on "host only" without
        // anyone having to remember to reset it.  The menu reaches it through this class's static
        // Instance handle, the same KitchenLib idiom it already uses for PUT_NetView.Active.
        internal bool AllowClientImports = false;

        // What the clients were last told, so a packet is only worth sending when that has changed...
        private bool _policyTold;
        private bool _policyToldValue;
        // ...and otherwise on a timer, which is what tells a player who joined later, or a client that
        // was not listening at the moment the host flipped its switch, without the host having to keep
        // track of who is connected.
        private float _policyToldAt;
        private const float PolicyRepeatSeconds = 2f;

        protected override void Initialise()
        {
            base.Initialise();
            Instance = this;
            _viewLinks = GetEntityQuery(
                ComponentType.ReadOnly<CLinkedView>(),
                ComponentType.ReadOnly<PUT_NetViewTag>());
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();
            if (Instance == this) Instance = null;
            PUT_Net.ClearPending();
        }

        /// Only a host world has a PerformCommandRouter (RouterManager.SetupRouters gives clients just
        /// LocalViewRouter + NetworkRouter), so only a host has anything to drain, and only the host may
        /// broadcast view data back.  AddNewViews - the system that gives our marker entity a real
        /// ViewIdentifier and tells the clients about it - has no [FilterModes] attribute either, so its
        /// ModeFilter defaults to GameSetupMode.Server and it is absent from client worlds (plan2 3.9).
        private static bool IsAuthority()
        {
            return Session.NetworkedPlayState != NetworkedPlayState.Client;
        }

        protected override void OnUpdate()
        {
            if (IsAuthority())
            {
                // The view entity itself is KitchenLib's job (ViewUtils.RegisterView -> ViewCreator),
                // which runs in every world; all that is left here is the host-only traffic.
                RefreshViewId();
                // Cheap: it stays quiet unless the gate has moved, or two seconds have passed since the
                // last time the clients were told.
                BroadcastImportPolicy();
                DrainRequests();
            }
            else
            {
                // A client world has no PerformCommandRouter, so nothing should ever reach Updates;
                // clear it regardless so it cannot leak.  The "host never answered" check runs here
                // because a client is the only side that has to wait for an answer.
                if (Updates.Count > 0) ClearUpdates();
                PUT_Net.TickReplyTimeout();
            }
        }

        /// Cache the ViewIdentifier AddNewViews assigned to our entity - SendUpdate needs it to reach
        /// the clients.  Reading CLinkedView (a system-state component) through a query is what
        /// DecorOnDemand does (plan2 4.4); GetComponentData on system-state components is unreliable.
        private void RefreshViewId()
        {
            NativeArray<CLinkedView> links = _viewLinks.ToComponentDataArray<CLinkedView>(Allocator.Temp);
            try
            {
                if (links.Length > 0)
                {
                    _viewId = links[0].Identifier;
                    _haveViewId = true;
                }
                else
                {
                    _haveViewId = false;   // not linked yet (or the entity is gone) - try again next frame
                }
            }
            finally
            {
                links.Dispose();
            }
        }

        /// Handle everything PerformCommandRouter delivered to HandleStateUpdate, oldest request first
        /// (the inherited ApplyUpdates walks the list newest-first, so walk it backwards ourselves),
        /// then forget all of it.
        private void DrainRequests()
        {
            if (Updates.Count == 0) return;
            for (int i = Updates.Count - 1; i >= 0; i--)
            {
                HandleRequest(Updates[i].Value);
            }
            ClearUpdates();
        }

        private void HandleRequest(PUT_RequestData request)
        {
            // Arrived as nil: this machine (or the one that sent it) is missing KitchenPlatePatch, so the
            // payload could not be packed.  There is nothing sensible to reply - the reply would not
            // survive either - so the client's own timeout message is what the player sees.
            if (request == null) return;

            PlateUpTool_Integration.TDbg("PUT_Net host received: " + request);

            if (request.ProtocolVersion != PUT_Net.ProtocolVersion)
            {
                SendToRequester(request.RequesterId, PUT_Kind.ReplyFail,
                    "The host and this game are using different PlateUpTool versions - please match them.");
                return;
            }

            switch (request.Kind)
            {
                case PUT_Kind.ExportRequest:
                    PUT_Exporter.RequestExport(request.ExportOption, request.RequesterId);
                    break;

                case PUT_Kind.ImportRequest:
                    // The gate, enforced where it has to be: here, on the host.  A client's own menu tries
                    // to say the same thing before it sends anything, but its copy of the answer is only
                    // ever as fresh as the last ImportPolicy broadcast, so this is the decision that counts.
                    //
                    // Host and single player never come through here at all - PUT_Net.RequestImport sends
                    // them straight into PUT_Exporter - so the host importing for itself is unaffected.
                    if (!AllowClientImports)
                    {
                        PlateUpTool_Integration.TDbg("PUT_Net host refusing a client import (client imports are off).");
                        SendToRequester(request.RequesterId, PUT_Kind.ReplyFail, PUT_Net.HostOnlyImportMessage);
                        return;
                    }
                    if (string.IsNullOrEmpty(request.State))
                    {
                        SendToRequester(request.RequesterId, PUT_Kind.ReplyFail, "The host received an empty design.");
                    }
                    else
                    {
                        PUT_Exporter.RequestImport(request.State, request.RequesterId);
                    }
                    break;

                default:
                    SendToRequester(request.RequesterId, PUT_Kind.ReplyFail, "The host did not understand the request.");
                    break;
            }
        }

        /// The only way back to a client is a view update on the host's own view identifier: the host's
        /// SplitRouter hands it to the local view object and to NetworkRouter (plan2 3.6).
        internal void SendToRequester(int requesterId, PUT_Kind kind, string message)
        {
            if (requesterId == 0 || !_haveViewId) return;
            SendUpdate(_viewId, new PUT_ViewData
            {
                ProtocolVersion = PUT_Net.ProtocolVersion,
                RequesterId = requesterId,
                Kind = kind,
                Message = message
            });
            PlateUpTool_Integration.TDbg("PUT_Net host sending: " + kind + " to " + requesterId);
        }

        /// The host's own menu flipping the import gate.  Nothing else moves the flag, and telling the
        /// clients about it is BroadcastImportPolicy's job, one frame later.
        internal void SetImportPolicy(bool allow)
        {
            if (AllowClientImports == allow) return;
            AllowClientImports = allow;
            _policyTold = false;   // makes BroadcastImportPolicy speak up on the next OnUpdate
        }

        /// "Everyone, this is where my import gate stands".  RequesterId 0 says it belongs to no single
        /// machine, which is what PUT_Net.HandleReply looks for before accepting a policy packet - and
        /// what it ignores on the host itself, whose own SendUpdate also reaches its local view object
        /// through the local half of SplitRouter.
        private void BroadcastImportPolicy()
        {
            // Nowhere to send it until AddNewViews has linked our view entity and handed us an identifier.
            // Dropping _policyTold here is deliberate: a world that has to re-link its view tells everybody
            // again rather than trusting that they still remember.
            if (!_haveViewId)
            {
                _policyTold = false;
                return;
            }

            // UnityEngine.Time on purpose: inside a system class the plain name Time is the game's own
            // SGameTime, and this timer is about real seconds (a host that has its pause menu open, or a
            // world running at a scaled time step, still has to keep telling its clients).
            bool repeatDue = UnityEngine.Time.realtimeSinceStartup - _policyToldAt >= PolicyRepeatSeconds;
            if (_policyTold && _policyToldValue == AllowClientImports && !repeatDue) return;

            if (!_policyTold || _policyToldValue != AllowClientImports)
            {
                PlateUpTool_Integration.TDbg("PUT_Net host: client imports are now " +
                    (AllowClientImports ? "allowed." : "not allowed (host only)."));
            }

            _policyTold = true;
            _policyToldValue = AllowClientImports;
            _policyToldAt = UnityEngine.Time.realtimeSinceStartup;

            SendUpdate(_viewId, new PUT_ViewData
            {
                ProtocolVersion = PUT_Net.ProtocolVersion,
                RequesterId = 0,
                Kind = PUT_Kind.ImportPolicy,
                AllowClientImports = AllowClientImports
            });
        }
    }

    /// Everything the menu talks to.
    internal static class PUT_Net
    {
        // 2: PUT_Kind.ImportPolicy and PUT_ViewData.AllowClientImports, i.e. the host's import gate.  It
        // went up rather than staying at 1 because a PlateUpTool that predates the gate would happily run
        // an import a newer host means to refuse - mixed versions get the "please match them" message
        // instead of quietly disagreeing about whether an import was allowed.
        internal const int ProtocolVersion = 2;

        // The one wording for "the host will not take an import from you", shared by the client's early
        // refusal (when it already knows) and the host's answer (when the client's copy was out of date).
        internal const string HostOnlyImportMessage =
            "The host has PlateUpTool set to host-only imports - ask them to switch \"Import from clients\" on in their PlateUpTool menu.";

        // Characters of state string we are willing to put on the wire.  The game splits/warns above
        // ~2000 byte packets (NetworkRouter + PlatformSettings.LargeMessageBehaviour) and a normal 16x12
        // design encodes to a couple of KB, so this is generous rather than a real limit - being over it
        // is refused with a message instead of hanging on a packet that never arrives.
        internal const int MaxStateLength = 20000;

        internal const float ReplyTimeoutSeconds = 10f;

        // ---------------------------------------- can our payloads even be packed on this machine?
        // The game serialises IViewData / IResponseData through closed tables generated ahead of time
        // (IViewDataFormatter and IResponseDataFormatter in Kitchen.MessagePack.Generated), and those
        // tables write nil for anything they do not know - which is every mod type, ours included.  That
        // is what KitchenPlatePatch ("PlatePatch" by DepletedNova, workshop item 3306089551) is for: its
        // Harmony prefixes on those two formatters fall back to reflection-based packing for exactly the
        // types the tables are missing, installed the moment its own mod class is constructed.  Every
        // KitchenLib mod that sends its own view/response DTOs depends on it - KitchenLib's own
        // achievement views included - so instead of duplicating its work we let the game round-trip one
        // of our payloads through its own serialiser (the same code path a real request takes) and say
        // so plainly when the answer comes back empty.
        private static bool _bridgeChecked;
        private static bool _bridgeWorks;

        internal static bool PayloadsAreBridged()
        {
            if (_bridgeChecked) return _bridgeWorks;
            _bridgeChecked = true;
            try
            {
                byte[] request = MessagePackUtility.Serialize<IResponseData>(new PUT_RequestData
                {
                    ProtocolVersion = ProtocolVersion,
                    Kind = PUT_Kind.ExportRequest,
                    ExportOption = 1
                });
                _bridgeWorks = MessagePackUtility.Deserialize<IResponseData>(request) is PUT_RequestData;

                if (_bridgeWorks)   // replies travel the other way, through the IViewData table
                {
                    byte[] reply = MessagePackUtility.Serialize<IViewData>(new PUT_ViewData
                    {
                        ProtocolVersion = ProtocolVersion,
                        RequesterId = 1,
                        Kind = PUT_Kind.ReplyNotice,
                        Message = ""
                    });
                    _bridgeWorks = MessagePackUtility.Deserialize<IViewData>(reply) is PUT_ViewData;
                }
            }
            catch (Exception ex)
            {
                _bridgeWorks = false;
                PlateUpTool_Integration.TWarn("PUT_Net: could not test the payload packing: " + ex.Message);
            }

            if (_bridgeWorks) PlateUpTool_Integration.TDbg("PUT_Net: network payloads pack correctly here.");
            else PlateUpTool_Integration.TWarn("PUT_Net: this machine cannot pack PlateUpTool payloads - KitchenPlatePatch has to be installed and enabled.");
            return _bridgeWorks;
        }

        // The request this *client* is waiting for an answer to (null when not waiting).
        private static PUT_RequestData pending;
        private static float pendingAt;

        // What the host says its import gate is, mirrored from its ImportPolicy broadcasts.  null means
        // "it has never told us": against a host running an older PlateUpTool, or in the first moments
        // after joining.  A menu with nothing to claim says nothing, leaves the buttons as they were, and
        // lets the host's own answer (or refusal) be the thing the player reads.
        internal static bool? HostAllowsClientImports = null;

        /// True for the host and for single player: everything can happen in process, as it always did.
        internal static bool IsLocalGame()
        {
            return Session.NetworkedPlayState.IsOwnGame();
        }

        /// True only for the hosting player of a *networked* game - the one place an import gate means
        /// something, since single player has no clients to gate and a client has no gate of its own to
        /// offer anybody.  This is where PUT_Menu shows (and only here) its "Import from clients" switch.
        internal static bool IsNetworkHost()
        {
            return Session.NetworkedPlayState == NetworkedPlayState.Host;
        }

        private static int LocalId()
        {
            return (int)InputSourceIdentifier.Identifier;
        }

        // -------------------------------------------------------------- client side: ask

        /// Export: the client reads nothing.  The host builds the state, builds the URL, and sends that
        /// finished URL back as a string; this machine opens it in its own browser.
        internal static void RequestExport(int option)
        {
            if (IsLocalGame())
            {
                PUT_Exporter.RequestExport(option, 0);
                return;
            }
            Send(new PUT_RequestData
            {
                ProtocolVersion = ProtocolVersion,
                RequesterId = LocalId(),
                Kind = PUT_Kind.ExportRequest,
                ExportOption = option
            });
        }

        /// Import: the client does the clipboard work (PNG / PNG-stego / URL text) locally and sends only
        /// the resulting state string; the host reports success or failure back.
        internal static void RequestImport()
        {
            if (IsLocalGame())
            {
                // Host / single player: this machine imports for itself, which the gate has never been
                // about and does not touch, whatever the host's menu switch says.
                PUT_Exporter.RequestImport(null, 0);
                return;
            }

            // Known-blocked, so refuse here rather than read a clipboard, encode a couple of kilobytes,
            // ship them and be handed the same sentence back a round trip later.  This is a courtesy to
            // the player, not the rule: PUT_NetSystem.HandleRequest is what actually decides.
            if (HostAllowsClientImports == false)
            {
                PlateUpTool_Integration.TDbg("PUT_Net: refusing a client-side import, the host has them switched off");
                PUT_Menu.ShowMessage(HostOnlyImportMessage);
                return;
            }

            string error;
            string state = PUT_Exporter.BuildStateFromClipboard(out error);
            if (state == null)
            {
                PUT_Menu.ShowMessage(error);
                return;
            }
            if (state.Length > MaxStateLength)
            {
                PUT_Menu.ShowMessage("That design is too large to send to the host.");
                return;
            }
            Send(new PUT_RequestData
            {
                ProtocolVersion = ProtocolVersion,
                RequesterId = LocalId(),
                Kind = PUT_Kind.ImportRequest,
                State = state
            });
            PUT_Menu.ShowMessage("Sending the design to the host...");
        }

        private static void Send(PUT_RequestData request)
        {
            PUT_NetView view = PUT_NetView.Active;
            if (view == null)
            {
                // The view object only appears if the HOST also runs PlateUpTool, because only the host
                // creates the view entity.  Its absence is the "host needs the mod" prompt.
                PlateUpTool_Integration.TWarn("PUT_Net: no host view object, refusing " + request.Kind);
                PUT_Menu.ShowMessage("PlateUpTool has to be installed and enabled by the host as well before this works.");
                return;
            }
            if (!PayloadsAreBridged())
            {
                // Without KitchenPlatePatch on this machine the request would leave as nil and the host
                // would never see it at all, so refuse here rather than wait for the timeout.
                PUT_Menu.ShowMessage("PlateUpTool needs KitchenPlatePatch installed and enabled on this machine to talk to the host.");
                return;
            }
            view.Outbox.Enqueue(request);
            pending = request;
            pendingAt = Time.realtimeSinceStartup;
        }

        // -------------------------------------------------------------- client side: answer

        /// Replies are broadcast to every client (that is all the view channel offers), so RequesterId
        /// decides whose screen this belongs to and every other machine ignores it.
        internal static void HandleReply(PUT_ViewData reply)
        {
            if (reply == null) return;                 // no union opener on the sender, or a foreign payload
            if (reply.ProtocolVersion != ProtocolVersion) return;

            // The import gate is a broadcast about the host, not an answer to one player's request, so it
            // is taken out of the "is this one mine" test below - and ignored by the host, which hears its
            // own SendUpdate through the local half of SplitRouter and has no use for being told what it
            // just decided.
            if (reply.Kind == PUT_Kind.ImportPolicy)
            {
                if (IsLocalGame()) return;
                if (HostAllowsClientImports != reply.AllowClientImports)
                {
                    HostAllowsClientImports = reply.AllowClientImports;
                    PlateUpTool_Integration.TDbg("PUT_Net client: the host has client imports " +
                        (HostAllowsClientImports == true ? "allowed." : "switched to host only."));
                }
                return;
            }

            if (reply.RequesterId != LocalId()) return;

            pending = null;
            PlateUpTool_Integration.TDbg("PUT_Net client received: " + reply);

            if (reply.Kind == PUT_Kind.ReplyUrl)
            {
                // "the server side generates the state/url, passed back as a string, and the client opens
                // it" - so the host never opens a browser for somebody else's request.
                PUT_Menu.ShowMessage("Opening your design in PlateUpTool...");
                try
                {
                    UnityEngine.Application.OpenURL(reply.Message);
                }
                catch (Exception ex)
                {
                    PlateUpTool_Integration.TError("OpenURL failed: " + ex.Message);
                    PlateUpTool_Integration.TDbg("PUT state: " + reply.Message);
                    PUT_Menu.ShowMessage("Could not open a browser - the link was written to the log.");
                }
            }
            else
            {
                PUT_Menu.ShowMessage(reply.Message);   // ReplyNotice / ReplyFail: show what the host said
            }
        }

        internal static void TickReplyTimeout()
        {
            if (pending == null) return;
            if (Time.realtimeSinceStartup - pendingAt < ReplyTimeoutSeconds) return;

            PUT_RequestData timedOut = pending;
            pending = null;
            PlateUpTool_Integration.TWarn("PUT_Net: no reply from the host to " + timedOut.Kind);
            PUT_Menu.ShowMessage("The host did not answer. PlateUpTool " + PlateUpTool_Integration.MOD_VERSION +
                " (which needs KitchenLib) has to be installed and enabled by the host as well, and both games need KitchenPlatePatch, for this to work.");
        }

        internal static void ClearPending()
        {
            pending = null;
            // A world going away takes its host's policy with it.  The next game has a different host
            // (or none at all), and a leftover "the host allows imports" from the previous one is exactly
            // the kind of thing that makes a menu lie about a switch nobody has touched yet.
            HostAllowsClientImports = null;
        }

        // -------------------------------------------------------------- host side: answer

        /// Called by PUT_Exporter when it has a finished URL: a local requester gets the browser opened
        /// here (what this mod always did), a remote requester gets the string and opens it itself.
        internal static void ReplyUrl(string url)
        {
            int requester = PUT_Exporter.ActiveRequesterId;
            if (requester == 0)
            {
                PlateUpTool_Integration.TDbg("PUT state: " + url);
                try
                {
                    UnityEngine.Application.OpenURL(url);
                }
                catch (Exception ex)
                {
                    PlateUpTool_Integration.TError("OpenURL failed: " + ex.Message);
                }
                return;
            }
            SendReply(requester, PUT_Kind.ReplyUrl, url);
        }

        /// Host feedback for the current request: shown on the host's own menu, and forwarded when the
        /// request came in over the network.  This is what makes PUT_Exporter.UserFeedback work remotely.
        internal static void NotifyRequester(string message)
        {
            PUT_Menu.ShowMessage(message);
            int requester = PUT_Exporter.ActiveRequesterId;
            if (requester != 0) SendReply(requester, PUT_Kind.ReplyNotice, message);
        }

        private static void SendReply(int requesterId, PUT_Kind kind, string message)
        {
            PUT_NetSystem system = PUT_NetSystem.Instance;
            if (system != null) system.SendToRequester(requesterId, kind, message);
        }
    }
}
