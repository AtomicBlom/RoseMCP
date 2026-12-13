namespace Library.Entities;

public sealed class Lock(int strength)
{
	public int Strength { get; } = strength;
}
