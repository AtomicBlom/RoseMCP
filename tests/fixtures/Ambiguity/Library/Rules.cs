using Library.Entities;

namespace Library;

public static class Rules
{
	public static Lock Make() => new Lock(3);
}
