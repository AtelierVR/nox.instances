using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Nox.Assets;
using Nox.CCK.Convertors;
using Nox.CCK.Mods.Events;
using Nox.CCK.Network.Assets;
using Nox.CCK.Sessions;
using Nox.CCK.Utils;
using Nox.Entities;
using Nox.Network.Assets;
using Nox.Players;
using Nox.Sessions;
using Nox.UI.Declarative;
using Nox.UI.Declarative.Layouts;
using Nox.Users;
using Nox.Worlds;
using UnityEngine;

namespace Nox.Instances.Runtime.client {
	public sealed class InstanceDocument : UiDocument {
		internal InstanceDocument(IContext context) : base(context) { }

		public static string GetStaticKey()
			=> "instance";

		internal static IDocument Create(IContext context)
			=> context?.Path == GetStaticKey()
				? new InstanceDocument(context).Build()
				: null;

		public override string Path
			=> GetStaticKey();

		private const float SideWidth = 420f;

		private static readonly HashSet<ISession> CancelledSessions = new();

		private IContext      _context;
		private Dictionary<string, object> _arguments = new();
		private Identifier              _identifier;
		private bool                    _loading;
		private bool                    _error;
		private bool                    _hasIdentifier;
		private bool                    _cacheHover;
		private bool                    _subscribed;
		private int                     _fetchToken;
		private int                     _playersToken;
		private float                   _joinProgress;
		private float                   _cacheProgress;
		private string                  _playerListSessionId;
		private ISession                _playerSession;
		private CancellationTokenSource _playersCts;
		private (IUser User, IInstancePlayer Player)[] _players = Array.Empty<(IUser, IInstancePlayer)>();
		private EventSubscription[]     _events = Array.Empty<EventSubscription>();

		public IInstance  Instance { get; private set; }
		public IWorld     World    { get; private set; }
		public IAssetFile Asset    { get; private set; }

		public override UiNode Render(IContext context) {
			_context = context;
			Subscribe();
			ApplyArguments(context);

			return Ui.Row(
				Ui.Props(
					("gap", "@dimen/gap-xl"),
					("width", "fill"),
					("height", "fill")
				),
				ProfileColumn(),
				AboutColumn(),
				PlayersColumn()
			);
		}

		#region Lifecycle

		public override void Dispose() {
			Unsubscribe();
			UnsubscribeSessionPlayers();

			_playersCts?.Cancel();
			_playersCts?.Dispose();
			_playersCts = null;
			_context    = null;
			_arguments  = null;
			Instance    = null;
			World       = null;
			Asset       = null;
			_players    = Array.Empty<(IUser, IInstancePlayer)>();
		}

		private void Subscribe() {
			if (_subscribed)
				return;

			var events = Main.Instance?.CoreAPI?.EventAPI;
			if (events == null)
				return;

			_subscribed = true;
			_events = new[] {
				events.Subscribe("asset_cache_added", OnCacheChanged),
				events.Subscribe("asset_cache_download", OnCacheChanged),
				events.Subscribe("asset_cache_removed", OnCacheChanged),
				events.Subscribe("session_added", OnSessionChanged),
				events.Subscribe("session_removed", OnSessionChanged),
				events.Subscribe("session_state_changed", OnSessionChanged),
				events.Subscribe("user_update", OnCacheChanged)
			};
		}

		private void Unsubscribe() {
			var events = Main.Instance?.CoreAPI?.EventAPI;

			if (events != null)
				foreach (var subscription in _events)
					events.Unsubscribe(subscription);

			_events     = Array.Empty<EventSubscription>();
			_subscribed = false;
		}

    private void ApplyArguments(IContext context) {
      var arguments = context.Arguments;

      if (ReferenceEquals(_arguments, arguments))
        return;

      _arguments = arguments;

      Identifier? identifier = null;
      IInstance given = null;
      IWorld world = null;
      IAssetFile asset = null;

      if (context.Has("instance")) {
        given = context.Get<IInstance>("instance");
        world = context.Get<IWorld>("world");
        asset = context.Get<IAssetFile>("asset");
      } else if (context.Has("identifier"))
        identifier = context.Get<object>("identifier") switch {
          string raw => Identifier.Parse(raw),
          Identifier parsed => parsed,
          _ => (Identifier?)null
        };
      else if (context.Has("id"))
        identifier = new Identifier("i", context.Get<uint>("id"), null, context.Get<string>("server"));
			if (identifier.HasValue) {
				Reset();

				_identifier    = identifier.Value;
				_hasIdentifier = true;
				Fetch();
				return;
			}

			if (given != null) {
				Reset();

				_identifier    = given.Identifier;
				_hasIdentifier = true;
				Instance       = given;
				World          = world;
				Asset          = asset;

				if (World == null)
					FetchWorldAsync().Forget();
				else if (Asset == null)
					FetchAssetAsync().Forget();

				RefreshPlayers();
				return;
			}

			if (Instance != null)
				return;

			if (_hasIdentifier) {
				Fetch();
				return;
			}

			_error = true;
		}

		private void Reset() {
			Instance             = null;
			World                = null;
			Asset                = null;
			_error               = false;
			_loading             = false;
			_cacheHover          = false;
			_joinProgress        = 0f;
			_cacheProgress       = 0f;
			_playerListSessionId = null;
			_players             = Array.Empty<(IUser, IInstancePlayer)>();
		}

		private static bool Get<T>(object[] arguments, int index, out T value) {
			if (arguments.Length > index && arguments[index] is T typed) {
				value = typed;
				return true;
			}

			value = default;
			return false;
		}

		#endregion

		#region Fetching

		private void Fetch() {
			var identifier = _identifier;
			var token      = ++_fetchToken;

			if (Instance == null) {
				_loading = true;
				_error   = false;
			}

			Invalidate();
			FetchAsync(identifier, token).Forget();
		}

		private async UniTaskVoid FetchAsync(Identifier identifier, int token) {
			var instance = Main.Instance != null
				? await Main.Instance.Fetch(identifier)
				: null;

			if (token != _fetchToken)
				return;

			_loading = false;
			_error   = instance == null;

			if (instance == null) {
				Invalidate();
				return;
			}

			Instance = instance;
			Invalidate();
			RefreshPlayers();

			var world = Main.WorldAPI != null
				? await Main.WorldAPI.Fetch(instance.World)
				: null;

			if (token != _fetchToken)
				return;

			World = world;
			Invalidate();

			var asset = Main.WorldAPI != null
				? await Main.WorldAPI.ResolveBundle(instance.World)
				: null;

			if (token != _fetchToken)
				return;

			Asset = asset;
			Invalidate();
		}

		private async UniTaskVoid FetchWorldAsync() {
			var instance = Instance;
			if (instance == null)
				return;

			var token = _fetchToken;
			var world = Main.WorldAPI != null
				? await Main.WorldAPI.Fetch(instance.World)
				: null;

			if (token != _fetchToken)
				return;

			World = world;
			Invalidate();

			if (Asset == null)
				FetchAssetAsync().Forget();
		}

		private async UniTaskVoid FetchAssetAsync() {
			var instance = Instance;
			if (instance == null)
				return;

			var token = _fetchToken;
			var asset = Main.WorldAPI != null
				? await Main.WorldAPI.ResolveBundle(instance.World)
				: null;

			if (token != _fetchToken)
				return;

			Asset = asset;
			Invalidate();
		}

		#endregion

		#region Events

		private void OnCacheChanged(EventData context)
			=> Invalidate();

		private void OnSessionChanged(EventData context) {
			Invalidate();

			if ((FindConnectedSession(Instance)?.Id) != _playerListSessionId)
				RefreshPlayers();
		}

		#endregion

		#region Layout

		private UiNode ProfileColumn()
			=> this.UseMemo(
				() => {
					var props = UiLayout.FluidSurface();
					props["width"]   = SideWidth;
					props["height"]  = "fill";
					props["padding"] = 0;
					props["gap"]     = 0;
					props["align"]   = "top-left";

					return Ui.Column(
						props,
						UiLayout.Profile(
							Thumbnail(),
							null,
							TitleNode(),
							IdentifierNode(),
							null,
							Instance == null
						)
					);
				},
				Instance,
				World,
				_loading,
				_error
			);

		private UiNode AboutColumn() {
			var boxes = new List<UiNode>(2);

			if (Instance != null)
				boxes.Add(ActionsBox());

			if (Instance != null && !string.IsNullOrEmpty(Description()))
				boxes.Add(DescriptionBox());

			var body = boxes.Count == 0
				? UiLayout.Body()
				: UiLayout.Body(
					Ui.Column(
						Ui.Props(
							("width", "fill"),
							("height", "auto"),
							("gap", "@dimen/gap-lg"),
							("align", "top-left")
						),
						boxes.ToArray()
					)
				);

			return UiLayout.Card(
				1f,
				UiLayout.Header(HeaderTitleNode(), "icons/location.png"),
				body
			);
		}

		private UiNode PlayersColumn()
			=> UiLayout.SideMenu(
				"@localizations/instance.players.title",
				"icons/group.png",
				SideWidth,
				_players.Length == 0
					? State("icons/group.png", "instance.no_players")
					: UiLayout.Body(PlayersContent())
			);

		private UiNode PlayersContent() {
			var rows = new UiNode[_players.Length];

			for (var i = 0; i < _players.Length; i++)
				rows[i] = Ui.Column(
					Ui.Props(
						("width", "fill"),
						("height", "auto"),
						("gap", 0),
						("padding", "0,0,0,16")
					),
					PlayerRow(_players[i])
				);

			return Ui.Column(
				Ui.Props(
					("width", "fill"),
					("height", "auto"),
					("gap", 0),
					("align", "top-left")
				),
				rows
			);
		}

		private UiNode PlayerRow((IUser User, IInstancePlayer Player) entry) {
			var user    = entry.User;
			var display = !string.IsNullOrEmpty(entry.Player.Display)
				? entry.Player.Display
				: !string.IsNullOrEmpty(user?.Display)
					? user.Display
					: user?.Username ?? entry.Player.Identifier.ToString();

			var status = user?.Presence?.Text;

			return UiLayout.EmbedRow(
				user?.Banner,
				user?.Thumbnail,
				$"@localizations/instance.player.title(\"{display}\")",
				string.IsNullOrEmpty(status)
					? null
					: $"@localizations/instance.player.status(\"{status}\")",
				() => OpenPlayer(entry),
				user?.Presence?.Status.ToColor()
			);
		}

		private UiNode TitleNode() {
			if (Instance == null)
				return Ui.Text(
					StateLabel(),
					Ui.Props(
						("style", UiLayout.TITLE_STYLE),
						("size", 36),
						("align", "middle-center"),
						("width", "fill")
					)
				);

			var node = Ui.Text(
				"@localizations/instance.title",
				Ui.Props(
					("style", UiLayout.TITLE_STYLE),
					("size", 36),
					("align", "middle-center"),
					("width", "fill")
				)
			);
			node.Props["args"] = new object[] { TitleText() };
			return node;
		}

		private UiNode IdentifierNode() {
			if (Instance == null)
				return Ui.Text(
					StateLabel(),
					Ui.Props(
						("style", UiLayout.CAPTION_STYLE),
						("align", "middle-center"),
						("width", "fill")
					)
				);

			var node = Ui.Text(
				"@localizations/instance.identifier",
				Ui.Props(
					("style", UiLayout.CAPTION_STYLE),
					("align", "middle-center"),
					("width", "fill")
				)
			);
			node.Props["args"] = new object[] {
				Instance.Identifier.ToString(),
				Instance.Id.ToString(),
				Instance.Server
			};
			return node;
		}

		private UiNode HeaderTitleNode() {
			var node = Ui.Text(
				Instance == null ? StateLabel() : "@localizations/instance.about.title",
				Ui.Props(("style", UiLayout.TITLE_STYLE))
			);

			if (Instance != null)
				node.Props["args"] = new object[] { TitleText() };

			return node;
		}

		private static UiNode State(string icon, string key)
			=> Ui.Column(
				Ui.Props(("style", UiLayout.STATE_STYLE)),
				Ui.Image(icon, Ui.Props(("style", UiLayout.STATE_ICON_STYLE))),
				Ui.Text("@localizations/" + key, Ui.Props(("style", UiLayout.STATE_LABEL_STYLE)))
			);

		private string StateLabel()
			=> _loading || (Instance == null && !_error)
				? "@localizations/instance.loading"
				: "@localizations/instance.error";

		private string TitleText() {
			if (Instance == null)
				return null;

			if (!string.IsNullOrEmpty(Instance.Title))
				return Instance.Title;

			var title = World?.Title?.Resolve();

			return !string.IsNullOrEmpty(title)
				? title
				: Instance.Identifier.ToString();
		}

		private string Thumbnail() {
			if (Instance == null)
				return null;

			if (!string.IsNullOrEmpty(Instance.Thumbnail))
				return Instance.Thumbnail;

			return World?.BestImage(1f)?.Url;
		}

		private string Description() {
			if (!string.IsNullOrEmpty(Instance?.Description))
				return Instance.Description;

			return World?.Description?.Resolve();
		}

		#endregion

		#region Actions

		private UiNode ActionsBox()
			=> Ui.Column(
				Ui.Props(
					("style", UiLayout.BOX_STYLE),
					("width", "fill"),
					("height", "auto"),
					("align", "top-left")
				),
				Ui.Text(
					"@localizations/instance.about.actions",
					Ui.Props(
						("style", UiLayout.CAPTION_STYLE),
						("color", "@color/text-strong")
					)
				),
				Ui.Element(
					"grid",
					Ui.Props(
						("width", "fill"),
						("height", "auto"),
						("gap", "@dimen/gap"),
						("cell", new Vector2(150f, 100f)),
						("align", "upper-center")
					),
					new List<UiNode>(2) {
						JoinTile(),
						CacheTile()
					}
				)
			);

		private UiNode JoinTile() {
			var instance = Instance;

			_joinProgress = 0f;

			if (instance == null)
				return UiLayout.ActionTile(
					"icons/distance.png",
					"@localizations/instance.join.error",
					null,
					true,
					null,
					null,
					new Func<float>(() => _joinProgress)
				);

			if (FindConnectedSession(instance) != null)
				return UiLayout.ActionTile(
					"icons/refresh.png",
					"@localizations/instance.join.rejoin",
					OnJoinPressed,
					false,
					null,
					null,
					new Func<float>(() => _joinProgress)
				);

			if (instance.Connection == null)
				return UiLayout.ActionTile(
					"icons/distance.png",
					"@localizations/instance.join.not_joinable",
					null,
					true,
					null,
					null,
					new Func<float>(() => _joinProgress)
				);

			var pending = FindPendingSession(instance);
			if (pending != null) {
				_joinProgress = Progress(pending);

				return UiLayout.ActionTile(
					pending.State.Cancelable ? "icons/cancel.png" : "icons/distance.png",
					pending.State.Cancelable
						? "@localizations/instance.join.cancel"
						: "@localizations/instance.join.connecting",
					OnJoinPressed,
					!pending.State.Cancelable,
					null,
					null,
					new Func<float>(() => _joinProgress)
				);
			}

			return UiLayout.ActionTile(
				"icons/distance.png",
				"@localizations/instance.join",
				OnJoinPressed,
				false,
				null,
				null,
				new Func<float>(() => _joinProgress)
			);
		}

		private UiNode CacheTile() {
			_cacheProgress = Downloading ? Mathf.Clamp01(Download.Progress) : 0f;

			return UiLayout.ActionTile(
				"icons/cache" + CacheState + ".png",
				"@localizations/instance.cache." + CacheLabel,
				OnCachePressed,
				Asset == null,
				() => SetCacheHover(true),
				() => SetCacheHover(false),
				new Func<float>(() => _cacheProgress)
			);
		}

		private void SetCacheHover(bool value) {
			if (_cacheHover == value)
				return;

			_cacheHover = value;
			Invalidate();
		}

		private void OnJoinPressed() {
			var instance = Instance;
			if (instance == null)
				return;

			var connected = FindConnectedSession(instance);
			if (connected != null) {
				CancelledSessions.Add(connected);
				Join(instance);
				Invalidate();
				return;
			}

			var pending = FindPendingSession(instance);
			if (pending != null) {
				if (pending.State.Cancelable)
					CloseSessionAsync(pending).Forget();
				return;
			}

			Join(instance);
		}

		private static void Join(IInstance instance) {
			var connection = instance?.Connection;
			if (instance == null || connection == null || Main.SessionAPI == null)
				return;

			Main.SessionAPI.TryMake(
				"external:" + connection.GetMethod(),
				new Dictionary<string, object> {
					{ "set_current", true },
					{ "instance", instance.Identifier },
					{ "title", instance.Title ?? instance.Identifier.ToString() },
					{ "short_name", instance.Name ?? instance.Identifier.ToString() },
					{ "thumbnail", Main.NetworkAPI?.FetchTexture(instance.Thumbnail) },
					{ "data", connection.GetData<JObject>() }
				},
				out _
			);
		}

		private static async UniTaskVoid CloseSessionAsync(ISession session) {
			if (session == null)
				return;

			CancelledSessions.Add(session);

			var api = Main.SessionAPI;
			if (api != null)
				await api.Close(session.Id);
		}

		private void OpenPlayer((IUser User, IInstancePlayer Player) entry) {
			if (entry.User != null)
        		Context?.Tab?.Navigate("users", ("user", entry.User));
      		else
        		Context?.Tab?.Navigate("users", ("identifier", entry.Player.Identifier));
		}

		#endregion

		#region Description

		private UiNode DescriptionBox()
			=> Ui.Column(
				Ui.Props(
					("style", UiLayout.BOX_STYLE),
					("width", "fill"),
					("height", "auto"),
					("align", "top-left")
				),
				Ui.Text(
					"@localizations/instance.about.description",
					Ui.Props(
						("style", UiLayout.CAPTION_STYLE),
						("color", "@color/text-strong")
					)
				),
				Ui.Element(
					"text",
					Ui.Props(
						("markdown", Description()),
						("style", UiLayout.BODY_STYLE),
						("width", "fill"),
						("wrap", true)
					),
					(IEnumerable<UiNode>)null
				)
			);

		#endregion

		#region Cache

		private bool InCache
			=> Asset != null && Main.WorldAPI?.HasInCache(Asset.CacheKey()) == true;

		private ICaching Download
			=> Asset != null
				? Main.WorldAPI?.GetDownload(Asset.Url, Asset.CacheKey())
				: null;

		private bool Downloading
			=> Download is { IsRunning: true };

		private int CacheState {
			get {
				var state = ((InCache ? 1 : 0) << 2)
					| ((Downloading ? 1 : 0) << 1)
					| (_cacheHover ? 1 : 0);

				return state > 5
					? state - 4
					: state;
			}
		}

		private string CacheLabel
			=> CacheState switch {
				0 => "none",
				1 => "add",
				2 => "downloading",
				3 => "cancel",
				4 => "downloaded",
				5 => "remove",
				_ => "none"
			};

		private void OnCachePressed() {
			var asset = Asset;
			if (asset == null || Main.WorldAPI == null || Instance == null)
				return;

			var download = Download;

			if (download is { IsRunning: true }) {
				download.Cancel();
				Invalidate();
				return;
			}

			if (InCache) {
				Main.WorldAPI.RemoveFromCache(asset.CacheKey());
				Invalidate();
				return;
			}

			Main.WorldAPI.DownloadToCache(new IdentifierCache(Instance.World, asset)).Start().Forget();
			Invalidate();
		}

		#endregion

		#region Players

		private void RefreshPlayers()
			=> RefreshPlayersAsync().Forget();

		private async UniTaskVoid RefreshPlayersAsync() {
			var instance = Instance;
			var token    = ++_playersToken;

			_playersCts?.Cancel();
			_playersCts?.Dispose();
			_playersCts = null;

			if (instance == null) {
				UnsubscribeSessionPlayers();
				_playerListSessionId = null;
				_players             = Array.Empty<(IUser, IInstancePlayer)>();
				Invalidate();
				return;
			}

			var cts = new CancellationTokenSource();
			_playersCts = cts;

			var session = FindConnectedSession(instance);
			_playerListSessionId = session?.Id;

			if (session != null)
				SubscribeSessionPlayers(session);
			else
				UnsubscribeSessionPlayers();

			var players = session != null
				? GetSessionPlayers(session)
				: instance.Players ?? Array.Empty<IInstancePlayer>();

			_players = players
				.Select(player => ((IUser)null, player))
				.ToArray();
			Invalidate();

			var resolved = await ResolvePlayers(players, cts.Token);

			if (token != _playersToken)
				return;

			_players = resolved;
			Invalidate();
		}

		private static async UniTask<(IUser, IInstancePlayer)[]> ResolvePlayers(
			IInstancePlayer[] players,
			CancellationToken token
		) {
			var result = new List<(IUser, IInstancePlayer)>(players.Length);

			foreach (var group in players.GroupBy(p => p.Identifier.Server ?? Identifier.LOCAL_SERVER)) {
				if (token.IsCancellationRequested)
					return Array.Empty<(IUser, IInstancePlayer)>();

				var list = group.ToArray();

				if (group.Key == Identifier.LOCAL_SERVER || Main.UserAPI == null) {
					foreach (var player in list)
						result.Add(((IUser)null, player));
					continue;
				}

				var request = new Nox.CCK.Users.SearchRequest {
					Ids = list.Select(p => p.Identifier).ToArray()
				};

				var response = await Main.UserAPI
					.Search(request, group.Key)
					.AttachExternalCancellation(token);

				if (token.IsCancellationRequested)
					return Array.Empty<(IUser, IInstancePlayer)>();

				var users = response?.Items ?? Array.Empty<IUser>();

				foreach (var player in list) {
					var user = Array.Find(users, value => value.Identifier.Equals(player.Identifier));

					result.Add((user, player));
				}
			}

			return result.ToArray();
		}

		private static IInstancePlayer[] GetSessionPlayers(ISession session)
			=> (session.Entities?.GetEntities<IPlayer>() ?? Array.Empty<IPlayer>())
				.Select(player => (IInstancePlayer)new SessionInstancePlayer(player))
				.ToArray();

		private void SubscribeSessionPlayers(ISession session) {
			if (_playerSession == session)
				return;

			UnsubscribeSessionPlayers();
			_playerSession = session;
			session.Entities.OnEntityAdded.AddListener(OnSessionEntityChanged);
			session.Entities.OnEntityRemoved.AddListener(OnSessionEntityChanged);
		}

		private void UnsubscribeSessionPlayers() {
			if (_playerSession == null)
				return;

			_playerSession.Entities.OnEntityAdded.RemoveListener(OnSessionEntityChanged);
			_playerSession.Entities.OnEntityRemoved.RemoveListener(OnSessionEntityChanged);
			_playerSession = null;
		}

		private void OnSessionEntityChanged(IEntity entity) {
			if (entity is not IPlayer)
				return;

			RefreshPlayers();
		}

		private sealed class SessionInstancePlayer : IInstancePlayer {
			private readonly IPlayer _player;

			public SessionInstancePlayer(IPlayer player)
				=> _player = player;

			public Identifier Identifier
				=> _player.Identifier;

			public string Display
				=> _player.Display;
		}

		#endregion

		#region Sessions

		private static ISession FindPendingSession(IInstance instance) {
			if (instance == null)
				return null;

			foreach (var session in Main.SessionAPI?.GetSessions() ?? Array.Empty<ISession>()) {
				if (!session.GetInstance().Equals(instance.Identifier))
					continue;

				if (CancelledSessions.Contains(session))
					continue;

				if (session.State.IsFinished())
					continue;

				return session;
			}

			return null;
		}

		private static ISession FindConnectedSession(IInstance instance) {
			if (instance == null)
				return null;

			foreach (var session in Main.SessionAPI?.GetSessions() ?? Array.Empty<ISession>()) {
				if (!session.GetInstance().Equals(instance.Identifier))
					continue;

				if (CancelledSessions.Contains(session))
					continue;

				if (!session.State.IsReady())
					continue;

				if (session is INetworkSession network && !network.IsConnected)
					continue;

				return session;
			}

			return null;
		}

		private static float Progress(ISession session) {
			if (session == null)
				return 0f;

			var progress = session.State.Progress;

			return Mathf.Clamp01(progress < 0f ? 0f : progress);
		}

		#endregion
	}
}
