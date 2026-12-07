namespace Rpg.VerifierWorker;

/// <summary>Configuration section <c>Verifier</c> (spec battle-verify 3.6).</summary>
public sealed class VerifierOptions
{
    public const string Section = "Verifier";

    /// <summary>The step pool (spec run-verify 3.4).</summary>
    public SegmentOptions Segment { get; set; } = new();

    /// <summary>A replay that runs longer is killed (the whole process tree) and counts as a runner error.</summary>
    public TimeSpan ProcessTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Runner errors after which a job is dead-lettered.</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>The godot executable (the .NET build, headless capable).</summary>
    public string GodotPath { get; set; } = "godot";

    /// <summary>The client-godot project folder the replay runs from.</summary>
    public string ProjectPath { get; set; } = "client-godot";

    /// <summary>Content the replay loads (the runner's --content-root); empty = the runner's default, res://content/.</summary>
    public string ContentRoot { get; set; } = "";

    /// <summary>Frames after which Godot quits whatever happens (the headless safeguard).</summary>
    public int QuitAfterFrames { get; set; } = 200000;

    /// <summary>
    /// Ruleset versions this worker verifies. Empty = only its own. The replay always runs this worker's own project, so
    /// list another version only when that project is known to replay it identically (an operator's promise): otherwise an
    /// honest battle is rejected, and the verdict records only the worker's version.
    /// </summary>
    public string[] AcceptedRulesets { get; set; } = [];

    /// <summary>Overrides the version read from the project (tests and e2e); empty = ask Godot once at startup.</summary>
    public string RulesetVersion { get; set; } = "";

    /// <summary>
    /// The static member id of the main consumer (spec kafka-jobs K7): unique per worker; empty = the machine name. A
    /// restarted worker with the same id takes its partitions back at once, with no rebalance.
    /// </summary>
    public string InstanceId { get; set; } = "";

    public string EffectiveInstanceId => string.IsNullOrWhiteSpace(InstanceId) ? Environment.MachineName : InstanceId;

    /// <summary>How long a stopping worker lets running jobs finish before it gives the rest back to the broker.</summary>
    public TimeSpan ShutdownGrace { get; set; } = TimeSpan.FromSeconds(70);  // longer than ProcessTimeout
}

/// <summary>Configuration section <c>Verifier:Segment</c>: the step pool's slots (spec run-verify 3.4, kafka-jobs K3).</summary>
public sealed class SegmentOptions
{
    public int Concurrency { get; set; } = 2;

    /// <summary>A step replay that runs longer is killed and counts as a runner error.</summary>
    public TimeSpan ProcessTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// The slot watchdog (spec kafka-jobs F19) trips for a slot still busy <see cref="ProcessTimeout"/> plus this long: the
    /// worker goes unready, lets the other slots finish, commits their offsets and exits non-zero.
    /// </summary>
    public TimeSpan WatchdogMargin { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Configuration section <c>Runs</c> (spec economy-split E4, E11): where the worker asks for a step's input, and the Keycloak
/// client it asks as (client credentials; the token carries the <c>runs-internal</c> role). The worker has no database and
/// no Redis.
/// </summary>
public sealed class RunsOptions
{
    public const string Section = "Runs";

    /// <summary>Runs' base URL (the API), e.g. <c>http://127.0.0.1:5000</c>.</summary>
    public string BaseUrl { get; set; } = "http://127.0.0.1:5000";

    /// <summary>How long one input request may take before it counts as Runs being unreachable (F17: the next retry tier).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The realm's token endpoint (<c>…/realms/{realm}/protocol/openid-connect/token</c>). Empty = no token is sent
    /// (tests with a stand-in Runs; Runs itself refuses an anonymous request).</summary>
    public string TokenEndpoint { get; set; } = "";

    public string ClientId { get; set; } = "rpg-verifier";

    /// <summary>The confidential client's secret (user-secrets, an environment variable or <c>infra/.env</c>; never committed
    /// for the player realm).</summary>
    public string ClientSecret { get; set; } = "";
}
