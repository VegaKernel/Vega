namespace Vega.Contracts.Players;

public readonly record struct PlayerSessionOpened(
	PlayerSessionId SessionId,
	PlayerId PlayerId,
	string PlayerName,
	DateTimeOffset Timestamp);

public readonly record struct PlayerSessionClosed(
	PlayerSessionId SessionId,
	PlayerId PlayerId,
	string PlayerName,
	DateTimeOffset Timestamp);

public interface IPlayerSessionLifecycle
{
	event Action<PlayerSessionOpened>? Opened;

	event Action<PlayerSessionClosed>? Closed;
}

/// <summary>Game-thread notification before the old session is retired. Its slot may already hold a different native player.</summary>
public interface IPlayerSessionClosing
{
    event Action<PlayerSessionClosed>? Closing;
}

/// <summary>Optional native first-world-entry boundary, before gameplay and character restoration.</summary>
public interface IPlayerSessionEnteredWorld
{
    event Action<PlayerSnapshot>? EnteredWorld;
}
