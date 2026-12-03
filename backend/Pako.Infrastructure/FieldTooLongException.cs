namespace Pako.Infrastructure;

public class FieldTooLongException : Exception
{
    public FieldTooLongException(string field, int maxLength)
        : base($"{field} exceeds {maxLength} characters.")
    {
        Field = field;
        MaxLength = maxLength;
    }

    public string Field { get; }
    public int MaxLength { get; }
}
