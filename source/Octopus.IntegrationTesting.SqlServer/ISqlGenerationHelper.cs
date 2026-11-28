namespace Octopus.IntegrationTesting;

public interface ISqlGenerationHelper
{
    string TableIdentifier(Table table);

    string ColumnIdentifier(Column column);

    string SqlLiteral(string sqlType, object value);
}
