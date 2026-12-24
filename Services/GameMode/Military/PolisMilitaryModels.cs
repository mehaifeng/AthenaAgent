namespace Athena.UI.Services.GameMode;

/// <summary>V2 爱琴海动态战舰实体（己方三列桨战舰 / 海盗黑帆战船 / 两栖登陆运兵船，船名 ≤ 4 字）。</summary>
public sealed record PolisWarship(
    string Id,
    string Name,
    string Side,          // "polis" | "pirate"
    string Kind,          // "trireme" | "galley" | "transport"
    double X,
    double Z,
    double Yaw,
    int Hp,
    int MaxHp,
    bool OnFire = false,
    string State = "patrol", // "patrol" | "engaging" | "ramming" | "boarding" | "landing" | "sinking"
    int CrewCount = 12);

/// <summary>V2 陆地攻城战状态机（无需主角介入，100% 全自主交锋、轰墙、纵火、反击与结算）。</summary>
public sealed record PolisSiegeBattle(
    string Id,
    string Title,
    string Phase,          // "approaching" | "breaching" | "street_clash" | "victory" | "defeat"
    string? TargetWallId,
    string? TargetBuildingId,
    double EntryX,
    double EntryZ,
    int EnemyRaiders,
    int EnemyArchers,
    int EnemyArsonists,
    int EnemyRams,
    int EnemyMorale,       // 0..100，跌破 18 自动溃逃
    int StartedDay,
    double ElapsedHours = 0.0,
    string? TacticalNote = null,
    bool Resolved = false);
