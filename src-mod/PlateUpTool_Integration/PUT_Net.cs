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
    //           -> builds the URL itself and opens it (export) / a message in the menu (import)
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
    //
    // Trust model (what a client assumes about the machine it joined):
    //   PlateUp is host authoritative and joining somebody's lobby is a leap of faith, so everything the
    //   host can send is treated as hostile input.  Four rules keep that from mattering much:
    //
    //   1. The host sends DATA, never a URL.  An export reply carries the finished state string and the
    //      client builds the URL itself from PUT_Exporter.BuildSafeUrl, from a fixed table of three
    //      prefixes, from the export option it chose for itself.  A host cannot point a client's browser
    //      anywhere it does not already control.
    //   2. A reply only counts if this machine asked for it.  Every request carries a random ReplyToken
    //      that the host has to echo, and HandleReply ignores anything while no request is outstanding.
    //      That also stops one client from making the host speak to another player (see PUT_NetSystem).
    //   3. Everything is capped and rate limited in both directions (MaxStateLength, MaxMessageLength,
    //      MaxPacketsPerSecond), so a hostile peer cannot flood a menu or the log.
    //   4. Free text from the other side goes through PUT_Menu.ShowMessage, which truncates it and strips
    //      rich-text markup, so it is shown as plain words and nothing else.
    // ================================================================================================

    /// Request kinds (client -> host) and reply kinds (host -> client), kept in separate value ranges
    /// so a mis-routed packet can never be mistaken for a request.
    // Public because the payload classes below are public (MessagePack reads them by reflection).
    public enum PUT_Kind
    {
        ExportRequest = 1,  // "work out the state of your room and send it back to me"
        ImportRequest = 2,  // "here is a state string, apply it to your room"

        ReplyState  = 11,   // Message = the finished state string only, never a URL: the client builds
                            // the URL on its own machine (see PUT_Exporter.BuildSafeUrl) and opens that.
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
        [Key(3)] public string Message;    // state string (ReplyState) or menu text (ReplyNotice / ReplyFail)

        // Only ImportPolicy uses this: the host's "clients may / may not import" switch, mirrored on each
        // client into PUT_Net.HostAllowsClientImports so its menu can say what the host currently allows.
        [Key(4)] public bool AllowClientImports;

        // [Key(5)] ReplyToken: the number the client put in the request this packet answers.  A reply
        // carrying any other number (or none, while nothing is outstanding) is not something this machine
        // asked for, so HandleReply drops it - which is also what stops one player's request being
        // answered on somebody else's screen.  ImportPolicy is the one packet with no request behind it,
        // and it is handled before the token is looked at.
        [Key(5)] public int ReplyToken;

        // Replies are events, not repeating state.  IncrementalViewSystemBase.SendUpdate skips a
        // payload that looks identical to the previous one (plan2 3.7), so without this a second reply
        // that happens to match the first would silently never be sent.
        public bool IsChangedFrom(PUT_ViewData previous) { return true; }

        // ToString is what lands in the log (the client logs the whole reply it receives), and Message is
        // a string the OTHER machine chose.  So the log gets a version this mod decides on: shortened, with
        // anything a log reader would take for a line break or a control code turned into a space.  A host
        // can still say something long, but it cannot write lines into another player's log file, and a
        // 20000 character design does not spam the log.  The full Message is still used where it matters -
        // BuildSafeUrl judges a state string, PUT_Menu sanitises text for the screen - only what gets
        // printed is shortened.
        public override string ToString() { return "PUT_ViewData " + Kind + " for " + RequesterId + ": " + ForLog(Message); }

        private const int LogTextLimit = 200;

        // A reply's Message in a shape that is short enough and flat enough to log.
        private static string ForLog(string text)
        {
            if (text == null) return "(nothing)";

            int take = text.Length < LogTextLimit ? text.Length : LogTextLimit;
            System.Text.StringBuilder sb = new System.Text.StringBuilder(take + 32);
            for (int i = 0; i < take; i++)
            {
                char c = text[i];
                sb.Append(c >= ' ' && c != '\u007f' ? c : ' ');
            }
            if (text.Length > take) sb.Append("... (").Append(text.Length).Append(" characters in all)");
            return sb.ToString();
        }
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

        // [Key(5)] ReplyToken: a random number this machine picked for this one request (PUT_Net.Send).
        // The host echoes it back in PUT_ViewData.ReplyToken, and a client only accepts an answer whose
        // token it recognises.  Without it a host could push a reply nobody asked for, and a client could
        // claim somebody else's RequesterId and have the host speak to them.
        [Key(5)] public int ReplyToken;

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

        // A hostile (or merely over-eager) client can send a packet every frame.  Count what arrives in a
        // sliding one-second window and quietly drop the rest: an export walks the room over several
        // frames, so being asked hundreds times a second is a way to make the host's CPU sweat.
        private int _incomingCount;
        private float _incomingWindowStart;
        private const int MaxPacketsPerSecond = 10;

        private bool IncomingAllowed()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now - _incomingWindowStart >= 1f)
            {
                _incomingWindowStart = now;
                _incomingCount = 0;
            }
            _incomingCount++;
            return _incomingCount <= MaxPacketsPerSecond;
        }

        private void HandleRequest(PUT_RequestData request)
        {
            // Arrived as nil: this machine (or the one that sent it) is missing KitchenPlatePatch, so the
            // payload could not be packed.  There is nothing sensible to reply - the reply would not
            // survive either - so the client's own timeout message is what the player sees.
            if (request == null) return;

            PlateUpTool_Integration.TDbg("PUT_Net host received: " + request);

            if (!IncomingAllowed())
            {
                PlateUpTool_Integration.TWarn("PUT_Net host: too many PlateUpTool packets this second, dropping one.");
                return;
            }

            if (request.ProtocolVersion != PUT_Net.ProtocolVersion)
            {
                SendToRequester(request.RequesterId, request.ReplyToken, PUT_Kind.ReplyFail,
                    "The host and this game are using different PlateUpTool versions - please match them.");
                return;
            }

            // One request at a time, whoever it came from.  PUT_Exporter keeps who asked in a static and
            // works over several frames, so without this a client's request could hijack an export the
            // host started for itself (its finished design landing on the client's screen instead) and two
            // clients could trample each other's import.
            if (PUT_Exporter.IsBusy())
            {
                SendToRequester(request.RequesterId, request.ReplyToken, PUT_Kind.ReplyFail,
                    "The host is still working on the last design - please try again in a moment.");
                return;
            }

            switch (request.Kind)
            {
                case PUT_Kind.ExportRequest:
                {
                    // Only the three options the menu actually offers; anything else falls back to the
                    // public site rather than reaching BuildSafeUrl with a number it does not recognise.
                    int option = PUT_Exporter.IsKnownOption(request.ExportOption)
                        ? request.ExportOption : PUT_Exporter.OptionPublic;
                    PUT_Exporter.RequestExport(option, request.RequesterId, request.ReplyToken);
                    break;
                }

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
                        SendToRequester(request.RequesterId, request.ReplyToken, PUT_Kind.ReplyFail, PUT_Net.HostOnlyImportMessage);
                        return;
                    }
                    else if (string.IsNullOrEmpty(request.State))
                    {
                        SendToRequester(request.RequesterId, request.ReplyToken, PUT_Kind.ReplyFail, "The host received an empty design.");
                    }
                    // Size limit, checked here rather than trusting the sender's own check: the client side
                    // has the same number, but a hostile client does not have to honour it, and decoding a
                    // needlessly huge string is a cheap way to make the host spend time and memory.
                    else if (request.State.Length > PUT_Net.MaxStateLength)
                    {
                        PlateUpTool_Integration.TWarn("PUT_Net host: refused an oversized design (" +
                            request.State.Length + " characters).");
                        SendToRequester(request.RequesterId, request.ReplyToken, PUT_Kind.ReplyFail, "That design is too large to send to the host.");
                    }
                    else
                    {
                        PUT_Exporter.RequestImport(request.State, request.RequesterId, request.ReplyToken);
                    }
                    break;

                default:
                    SendToRequester(request.RequesterId, request.ReplyToken, PUT_Kind.ReplyFail, "The host did not understand the request.");
                    break;
            }
        }

        /// The only way back to a client is a view update on the host's own view identifier: the host's
        /// SplitRouter hands it to the local view object and to NetworkRouter (plan2 3.6).
        ///
        /// replyToken is echoed straight back from the request being answered, because that is the only
        /// thing that makes the answer recognisable as an answer on the client (see PUT_Net.HandleReply).
        internal void SendToRequester(int requesterId, int replyToken, PUT_Kind kind, string message)
        {
            if (requesterId == 0 || !_haveViewId) return;
            SendUpdate(_viewId, new PUT_ViewData
            {
                ProtocolVersion = PUT_Net.ProtocolVersion,
                RequesterId = requesterId,
                ReplyToken = replyToken,
                Kind = kind,
                // Cap it here too: this is the host putting text on somebody else's screen, so a menu
                // message is trimmed to a sentence.  An exported design is a real payload rather than text,
                // so it gets the larger state limit - and the client refuses it over that anyway.
                Message = PUT_Net.ClampText(message, kind == PUT_Kind.ReplyState
                    ? PUT_Net.MaxStateLength : PUT_Net.MaxMessageLength)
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

        /// "Everyone, this is where my import gate stands".  It is a broadcast rather than an answer, so it
        /// carries RequesterId 0 (nobody's request) and ReplyToken 0 (nothing it replies to), and
        /// PUT_Net.HandleReply picks it out by its Kind before it starts asking "did I ask for this?".  The
        /// host ignores its own copy, whose SendUpdate also reaches its local view object through the local
        /// half of SplitRouter.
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
        // 3: PUT_ViewData.ReplyToken / PUT_RequestData.ReplyToken (a reply has to answer a request we
        // actually made) and PUT_Kind.ReplyUrl becoming ReplyState, i.e. an export reply now carries the
        // state string and the client builds its own URL.  Both are wire-format changes, so a client and a
        // host that disagree get the "please match them" message rather than half-working.
        internal const int ProtocolVersion = 3;

        // The one wording for "the host will not take an import from you", shared by the client's early
        // refusal (when it already knows) and the host's answer (when the client's copy was out of date).
        internal const string HostOnlyImportMessage =
            "The host has PlateUpTool set to host-only imports - ask them to switch \"Import from clients\" on in their PlateUpTool menu.";

        // Characters of state string we are willing to put on the wire.  The game splits/warns above
        // ~2000 byte packets (NetworkRouter + PlatformSettings.LargeMessageBehaviour) and a normal 16x12
        // design encodes to a couple of KB, so this is generous rather than a real limit - being over it
        // is refused with a message instead of hanging on a packet that never arrives.
        internal const int MaxStateLength = 20000;

        // The most Message we are willing to send, receive, or put on a menu.  Every message this mod
        // writes by hand is a short sentence, so these are about what a hostile peer could send us: a
        // received string is clamped before it is displayed, and an over-long one is dropped outright.
        internal const int MaxMessageLength = 500;
        internal const int MaxMenuTextLength = 300;

        // Packets per second, per direction, before we start ignoring a peer.  A player pressing a menu
        // button never gets near this; a hacked peer sending one packet per frame does.
        internal const int MaxRepliesPerSecond = 10;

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

        // The request this *client* is waiting for an answer to (null when not waiting).  It is also what
        // makes a reply trustworthy: HandleReply only accepts a packet that matches it, so nothing the host
        // invents on its own can reach the player's screen or their browser.
        private static PUT_RequestData pending;
        private static float pendingAt;

        // New replies get a fresh number from here, so a reply can only belong to the one request it
        // answers and a replayed packet cannot be mistaken for a live one.
        private static readonly System.Random TokenRng = new System.Random();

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

        /// Export: the client reads nothing about the room - the host works out the state string and sends
        /// it back.  The URL is built on THIS machine (PUT_Exporter.BuildSafeUrl) and opened here, so the
        /// host decides the design, never where this player's browser goes.
        internal static void RequestExport(int option)
        {
            // Only the three sites this mod knows how to open.  The menu can only pass one of them, but
            // this is the door the menu walks through, so it is where the number gets checked.
            if (!PUT_Exporter.IsKnownOption(option)) option = PUT_Exporter.OptionPublic;

            if (IsLocalGame())
            {
                // Our own game: no wire, so no token to echo (0 is the one number a client request never
                // uses, and RequestExport checks the option itself).
                PUT_Exporter.RequestExport(option, 0, 0);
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
                PUT_Exporter.RequestImport(null, 0, 0);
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
            // One request in flight per player.  A request replaces the one it is waiting on rather than
            // joining a queue, so the menu cannot build up a backlog - and the player hears that the host
            // is still busy instead of pressing twice and getting two answers.
            if (pending != null)
            {
                PlateUpTool_Integration.TDbg("PUT_Net: already waiting for the host to answer " + pending.Kind);
                PUT_Menu.ShowMessage("Still waiting for the host to answer your last request - one at a time, please.");
                return;
            }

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
            // The number the host has to echo back for us to believe the answer belongs to us.
            request.ReplyToken = TokenRng.Next(1, int.MaxValue);

            view.Outbox.Enqueue(request);
            pending = request;
            pendingAt = Time.realtimeSinceStartup;
        }

        // -------------------------------------------------------------- client side: answer

        /// Replies are broadcast to every client (that is all the view channel offers), so RequesterId says
        /// whose screen a packet belongs to and every other machine ignores it - but RequesterId is a small
        /// number the sender made up, so it is not what we trust.  AnswersPendingRequest is: a packet only
        /// reaches the player if it carries the token this machine sent for the request it is still waiting
        /// on (see PUT_Exporter's Trust model note at the top of this file).
        internal static void HandleReply(PUT_ViewData reply)
        {
            if (reply == null) return;                 // no union opener on the sender, or a foreign payload
            if (reply.ProtocolVersion != ProtocolVersion) return;

            // Rate limit before anything else is trusted, so even the packets that need no answer behind
            // them (the host's import-gate broadcasts) cannot be streamed into this player's log.
            if (!ReplyRateAllows())
            {
                PlateUpTool_Integration.TWarn("PUT_Net client: too many packets from the host this second, dropping one.");
                return;
            }

            // Menu text is the only part of a reply that reaches this player's screen, so the length cap
            // is applied at the door as well as inside PUT_Menu: nothing downstream has to stop and wonder
            // how long a host decided to make it.  ReplyState is left whole on purpose - BuildSafeUrl is
            // the one that decides whether it is a real design, and it has its own length limit there.
            if (reply.Kind != PUT_Kind.ReplyState)
                reply.Message = ClampText(reply.Message, MaxMessageLength);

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

            // Anything that is not the answer to our own outstanding request is dropped here, whatever
            // Kind it claims to be: this is the gate that stops a host opening a browser, or filling a
            // menu with words, for a player who never asked for anything.
            if (!AnswersPendingRequest(reply)) return;

            PUT_RequestData asked = pending;
            pending = null;
            PlateUpTool_Integration.TDbg("PUT_Net client received: " + reply);

            if (reply.Kind == PUT_Kind.ReplyState)
            {
                // The host sends the design, never a link.  The URL opened on this machine is built here,
                // from PUT_Exporter's fixed table of three sites and the export option this player picked
                // in their own menu, so a host cannot point this machine's browser at anything else.
                int option = PUT_Exporter.IsKnownOption(asked.ExportOption)
                    ? asked.ExportOption : PUT_Exporter.OptionPublic;
                string url = PUT_Exporter.BuildSafeUrl(reply.Message, option);

                if (url == null)
                {
                    PlateUpTool_Integration.TWarn("PUT_Net client: the host sent something that is not a readable " +
                        "PlateUpTool design (" + (reply.Message == null ? "nothing" : reply.Message.Length + " characters") +
                        "), so nothing was opened.");
                    PUT_Menu.ShowMessage("The host did not send a design this game could read.");
                    return;
                }

                PUT_Menu.ShowMessage("Opening your design in PlateUpTool...");
                try
                {
                    UnityEngine.Application.OpenURL(url);
                }
                catch (Exception ex)
                {
                    PlateUpTool_Integration.TError("OpenURL failed: " + ex.Message);
                    PlateUpTool_Integration.TDbg("PUT state: " + url);
                    PUT_Menu.ShowMessage("Could not open a browser - the design was written to the log.");
                }
            }
            else
            {
                PUT_Menu.ShowMessage(reply.Message);   // ReplyNotice / ReplyFail: show what the host said
            }
        }

        /// Is this packet the answer to the request this machine is waiting for?
        ///
        /// Three things have to line up, and each one closes a different hole:
        ///   * something has to be outstanding at all - otherwise the host is pushing a reply nobody asked
        ///     for, which is how a browser could be opened for a player who never pressed a button;
        ///   * the ReplyToken has to be the number we sent for this request - which also stops one client
        ///     naming another player's RequesterId and having the host speak on their screen;
        ///   * the Kind has to belong to the request we made - an export answer cannot turn up against an
        ///     import, and a Kind this mod does not know is nothing it can safely act on.
        private static bool AnswersPendingRequest(PUT_ViewData reply)
        {
            if (pending == null)
            {
                PlateUpTool_Integration.TWarn("PUT_Net client: ignoring a " + reply.Kind +
                    " from the host that none of our requests asked for.");
                return false;
            }
            if (reply.ReplyToken != pending.ReplyToken)
            {
                PlateUpTool_Integration.TWarn("PUT_Net client: ignoring a " + reply.Kind +
                    " from the host that does not answer our current request.");
                return false;
            }
            if (reply.Kind == PUT_Kind.ReplyState)
            {
                // Only an export request has an export answer.
                if (pending.Kind != PUT_Kind.ExportRequest) return false;
            }
            else if (reply.Kind != PUT_Kind.ReplyNotice && reply.Kind != PUT_Kind.ReplyFail)
            {
                PlateUpTool_Integration.TWarn("PUT_Net client: ignoring an unknown reply kind " + reply.Kind + ".");
                return false;
            }
            return true;
        }

        // Replies per second, over a sliding one-second window.  Answering one request must not turn into
        // a host streaming a thousand notices a second into this player's menu.
        private static int _replyCount;
        private static float _replyWindowStart;

        private static bool ReplyRateAllows()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now - _replyWindowStart >= 1f)
            {
                _replyWindowStart = now;
                _replyCount = 0;
            }
            _replyCount++;
            return _replyCount <= MaxRepliesPerSecond;
        }

        /// Shorten text to 'max' characters, marking that something was cut.  Null stays null.
        internal static string ClampText(string text, int max)
        {
            if (text == null || text.Length <= max) return text;
            return text.Substring(0, max) + "...";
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

        /// Called by PUT_Exporter when it has a finished design.
        ///
        /// Our own game (requester 0): build the URL and open it here, which is what this mod always did.
        /// A remote requester: send the STATE string and let that machine build its own URL from its own
        /// fixed table and its own chosen option - so the host never decides what a client's browser opens.
        internal static void ReplyExport(string state)
        {
            int requester = PUT_Exporter.ActiveRequesterId;

            if (requester == 0)
            {
                // The option this player picked is already held in PUT_Exporter.ExportOption.
                string url = PUT_Exporter.BuildSafeUrl(state, PUT_Exporter.ExportOption);
                if (url == null)
                {
                    PlateUpTool_Integration.TError("PUT_Net: the exported design did not encode to a readable " +
                        "state string, so no page was opened.");
                    return;
                }
                PlateUpTool_Integration.TDbg("PUT state: " + state);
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

            SendReply(requester, PUT_Kind.ReplyState, state);
        }

        /// Host feedback for the current request: shown on the host's own menu, and forwarded when the
        /// request came in over the network.  This is what makes PUT_Exporter.UserFeedback work remotely.
        internal static void NotifyRequester(string message)
        {
            PUT_Menu.ShowMessage(message);
            int requester = PUT_Exporter.ActiveRequesterId;
            if (requester != 0) SendReply(requester, PUT_Kind.ReplyNotice, message);
        }

        /// Every reply carries the token the request was sent with (PUT_Exporter.ActiveReplyToken), which
        /// is what lets the client tell an answer to its own request from a packet it never asked for.
        private static void SendReply(int requesterId, PUT_Kind kind, string message)
        {
            PUT_NetSystem system = PUT_NetSystem.Instance;
            if (system != null) system.SendToRequester(requesterId, PUT_Exporter.ActiveReplyToken, kind, message);
        }
    }
}
