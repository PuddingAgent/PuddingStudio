using PuddingAgentHub.Contracts;

namespace PuddingAgentHub;

/// <summary>Advisory signals for live CLI turns only. Never changes availability or task ownership.</summary>
public sealed class HubPeerActivity(TimeProvider? time = null)
{
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly Dictionary<HubPrincipal, PeerActivityLease> turns = [];
    private long nextDeclaration;

    public sealed record PeerActivityView(string Activity, string? WaitingFor = null, int? WaitSeconds = null,
        bool WaitingForYou = false, bool WaitCycle = false, string? CoordinationHint = null);

    public PeerActivityLease Open(HubPrincipal who)
    {
        lock (turns) return turns[who] = new PeerActivityLease(this, who);
    }

    // An API turn can observe peers without publishing a CLI wait declaration.
    public PeerActivityLease Observer(HubPrincipal who) => new(this, who);

    public bool IsWaiting(HubPrincipal who)
    {
        lock (turns) return turns.GetValueOrDefault(who)?.Waiting(clock.GetUtcNow()) == true;
    }

    public sealed class PeerActivityLease : IDisposable
    {
        private const int WarnAt = 3, CoolAt = 5;
        public const int CooldownSeconds = 30;
        // Some drivers schedule the next status check four or five minutes later.
        private static readonly TimeSpan PollGap = TimeSpan.FromMinutes(6);
        private static readonly TimeSpan WaitLifetime = TimeSpan.FromMinutes(10);
        private readonly HubPeerActivity hub;
        private readonly HubPrincipal who;
        private string? target;
        private DateTimeOffset since, renewed, lastPoll;
        private long declaration;
        private HashSet<string> busy = new(StringComparer.Ordinal);
        private int polls;
        private long boardVersion = -1;
        private DateTimeOffset lastBoardRead;
        private int boardReads;
        private readonly Dictionary<string, (long Cursor, DateTimeOffset At, int Count)> peeks = new(StringComparer.Ordinal);

        internal PeerActivityLease(HubPeerActivity hub, HubPrincipal who) => (this.hub, this.who) = (hub, who);

        public void Dispose()
        {
            lock (hub.turns)
            {
                if (hub.turns.GetValueOrDefault(who) != this) return;
                hub.turns.Remove(who);
                foreach (var other in hub.turns.Values)
                    if (other.target == who.AgentId && other.who.WorkspaceId == who.WorkspaceId &&
                        other.who.ActorId == who.ActorId) other.Reset();
            }
        }

        public void ResumeWork()
        {
            lock (hub.turns) Reset();
        }

        private void Reset()
        {
            target = null;
            polls = 0;
            boardReads = 0;
            busy.Clear();
        }

        // Cool down only the repeatedly requested resource. Other tools and voluntary handoff stay available.
        public void CheckRead(string method, string? peerId = null)
        {
            lock (hub.turns)
            {
                var now = hub.clock.GetUtcNow();
                var cooldown = TimeSpan.FromSeconds(CooldownSeconds);
                if (method == "hub_list_peers" && polls >= CoolAt && now - lastPoll < cooldown ||
                    method == "hub_board_get" && boardReads >= CoolAt && now - lastBoardRead < cooldown ||
                    method == "hub_peek_peer" && peerId != null && peeks.TryGetValue(peerId, out var read) &&
                        read.Count >= CoolAt && now - read.At < cooldown)
                    throw new HubException(HubError.RateLimited);
            }
        }

        public string? ObservePeek(string peerId, long cursor)
        {
            lock (hub.turns)
            {
                var now = hub.clock.GetUtcNow();
                var count = peeks.TryGetValue(peerId, out var prior) && cursor == prior.Cursor &&
                    now - prior.At < TimeSpan.FromSeconds(CooldownSeconds) ? prior.Count + 1 : 1;
                peeks[peerId] = (cursor, now, count);
                return count >= WarnAt
                    ? "进度未变化，请停止轮询。可用 hub_subscribe 订阅 peer_idle 后结束本轮。"
                    : null;
            }
        }

        public int ObserveBoard(long version)
        {
            lock (hub.turns)
            {
                var now = hub.clock.GetUtcNow();
                boardReads = boardVersion == version && now - lastBoardRead < PollGap
                    ? Math.Min(CoolAt, boardReads + 1) : 1;
                lastBoardRead = now;
                boardVersion = version;
                return boardReads;
            }
        }

        public int PeerPolls { get { lock (hub.turns) return polls; } }

        internal bool Waiting(DateTimeOffset now) => target != null && now - renewed < WaitLifetime;
        private bool Polling(DateTimeOffset now) => polls >= WarnAt && now - lastPoll < PollGap;
        private PeerActivityLease? Peer(string id) => hub.turns.GetValueOrDefault(who with { AgentId = id });

        // Follow declared edges only. A roster scan is not a declaration, even if just one peer is busy.
        private bool Cycle(DateTimeOffset now, out bool yieldFirst)
        {
            yieldFirst = true;
            var current = this;
            for (var i = 0; i < hub.turns.Count && current.Waiting(now); i++)
            {
                var id = current.target!;
                if (id == who.AgentId) return true;
                if (!busy.Contains(id) || Peer(id) is not { } next) break;
                if (next.declaration > declaration) yieldFirst = false;
                current = next;
            }
            return false;
        }

        /// <param name="visible">Fresh authorized roster, not user-supplied IDs.</param>
        /// <param name="waitingFor">Optional single peer whose availability this turn needs.</param>
        /// <param name="clearWait">Withdraw an earlier declaration.</param>
        public IReadOnlyDictionary<string, PeerActivityView> Observe(IReadOnlyDictionary<string, string?> visible,
            string? waitingFor = null, bool clearWait = false)
        {
            if (waitingFor != null)
            {
                if (clearWait || string.IsNullOrWhiteSpace(waitingFor)) throw new HubException(HubError.InvalidRequest);
                if (waitingFor == who.AgentId || !visible.ContainsKey(waitingFor)) throw new HubException(HubError.Forbidden);
            }
            var current = visible.Where(p => p.Value == "busy").Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            lock (hub.turns)
            {
                var now = hub.clock.GetUtcNow();
                if (clearWait || (target != null && (!Waiting(now) || !current.Contains(target)))) Reset();
                if (waitingFor != null && waitingFor != target)
                {
                    Reset();
                    if (current.Contains(waitingFor))
                    {
                        target = waitingFor;
                        since = renewed = now;
                        declaration = ++hub.nextDeclaration;
                    }
                }
                else if (waitingFor != null) renewed = now;

                if (waitingFor == null && !clearWait)
                {
                    polls = current.Count > 0 && busy.SetEquals(current) && now - lastPoll < PollGap
                        ? Math.Min(CoolAt, polls + 1) : 1;
                    lastPoll = now;
                }
                else polls = 0;
                busy = current;
                var cycle = Cycle(now, out var yieldFirst);
                var views = new Dictionary<string, PeerActivityView>(StringComparer.Ordinal);
                string? warn = null;
                foreach (var (id, status) in visible)
                {
                    var peer = status == "busy" ? Peer(id) : null;
                    var waiting = peer?.Waiting(now) == true;
                    var polling = peer?.Polling(now) == true;
                    var otherTarget = waiting ? peer!.target : null;
                    var forMe = otherTarget == who.AgentId;
                    var inCycle = cycle && target == id;
                    string? hint = null;
                    if (inCycle)
                        hint = yieldFirst
                            ? "检测到循环等待。你是最后登记的一方，请停止轮询，说明阻塞点并结束本轮，释放占用。"
                            : "检测到循环等待。停止轮询，按原分工推进独立工作，受阻时交接并结束本轮。";
                    else if (forMe)
                        hint = "对方正在等你。请勿反过来等它空闲，先完成自己的交付或说明阻塞并结束本轮。";
                    else if ((target == null || target == id) && !waiting &&
                        Polling(now) && polling && peer!.busy.Contains(who.AgentId))
                        hint = "双方都在反复查询，可能互等。停止轮询，用已有回信确认分工和唯一负责人，受阻时说明原因并结束本轮。";
                    if (status == "busy" && (warn == null || id == target)) warn = id;
                    views[id] = new(waiting ? "waiting" : polling ? "polling" : status ?? "unknown",
                        forMe || otherTarget != null && visible.ContainsKey(otherTarget) ? otherTarget : null,
                        waiting ? (int)(now - peer!.since).TotalSeconds : null, forMe, inCycle, hint);
                }
                if (warn != null && Polling(now) && views.Values.All(v => v.CoordinationHint == null))
                    views[warn] = views[warn] with { CoordinationHint =
                        "连续查询的忙碌名单未变化。请停止轮询，优先做独立工作。需要等待时，主会话用 hub_subscribe 订阅 peer_idle 后结束本轮，委派会话请交接。" };
                if (warn != null && polls >= CoolAt)
                    views[warn] = views[warn] with { CoordinationHint = views[warn].CoordinationHint +
                        " 同伴查询冷却 30 秒。停止轮询并结束空等，不要设置定时查询。" };
                return views;
            }
        }
    }
}
