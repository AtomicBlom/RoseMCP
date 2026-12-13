using Library.Entities;

namespace Library;

public static class Rules
{
	public static Lock Make() => new Lock(3);

#if NET10_0_OR_GREATER
	public static Lock Newer() => new Lock(10);
#endif
}
