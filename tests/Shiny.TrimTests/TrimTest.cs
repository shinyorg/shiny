namespace Shiny.TrimTests;


public record TrimTest(string Name, Func<Task> Run);


static class Assert
{
    public static void True(bool condition, string message)
    {
        if (!condition)
            throw new TrimTestException(message);
    }

    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new TrimTestException($"{what}: expected '{expected}', got '{actual}'");
    }

    public static T NotNull<T>(T? value, string what) where T : class
        => value ?? throw new TrimTestException($"{what} was null");
}


public class TrimTestException(string message) : Exception(message);
