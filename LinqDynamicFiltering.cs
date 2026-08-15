using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.RegularExpressions;

namespace DSO.Core.DynamicLinq
{
    public class LingFilterParameter
    {
        public string PropertyName { get; set; }
        public string Operator { get; set; } // "eq", "gt", "contains", "in" vb.
        public string Value { get; set; }
    }

    public static class LinqDynamicFiltering
    {
        // Önbellek anahtarı artık hem T tipini hem de filtre ifadesini içerir
        private static readonly ConcurrentDictionary<(Type Type, string Filter), object> _filterCache = new();

        private static readonly Regex FilterRegex = new Regex(
            @"^(?<prop>\w+)\s*(?<op>(?<!\\)(\*==|\^==|\$==|\*=|==|!=|>=|<=|\^=|\$=|>|<|=|\?\?|!!))\s*(?<val>.*)$",
            RegexOptions.Compiled);

        /// <summary>
        /// Sınıf veya Entity listeleri için parantezli string sorguları çözerek Expression üretir.
        /// hem IEnumerable<T> hem de IQueryable<T> ile uyumludur.
        /// </summary>
        public static Expression<Func<T, bool>> GetFilter<T>(string filterExpression)
        {
            if (string.IsNullOrWhiteSpace(filterExpression))
                return _ => true;

            var cacheKey = (Type: typeof(T), Filter: filterExpression.Replace(" ", ""));
            if (_filterCache.TryGetValue(cacheKey, out var cachedFilter))
                return (Expression<Func<T, bool>>)cachedFilter;

            var param = Expression.Parameter(typeof(T), "x");
            Expression bodyExpression = ParseExpressionWithParentheses(filterExpression.Trim(), typeof(T), param);

            var lambda = Expression.Lambda<Func<T, bool>>(bodyExpression, param);

            _filterCache.TryAdd(cacheKey, lambda);
            return lambda;
        }

        /// <summary>
        /// Doğrudan FilterParameter nesnesi üzerinden jenerik Expression üretir.
        /// </summary>
        public static Expression<Func<T, bool>> GetFilter<T>(LingFilterParameter parameter)
        {
            if (parameter == null || string.IsNullOrEmpty(parameter.PropertyName))
                return _ => true;

            var cacheKey = (Type: typeof(T), Filter: $"{parameter.PropertyName}_{parameter.Operator}_{parameter.Value?.Replace(" ", "")}");

            return (Expression<Func<T, bool>>)_filterCache.GetOrAdd(cacheKey, _ =>
            {
                var param = Expression.Parameter(typeof(T), "x");
                var bodyExpression = BuildExpressionFromParameter(parameter, typeof(T), param);
                return Expression.Lambda<Func<T, bool>>(bodyExpression, param);
            });
        }

        private static Expression ParseExpressionWithParentheses(string expression, Type entityType, ParameterExpression param)
        {
            expression = expression.Trim();

            while (expression.StartsWith("(") && expression.EndsWith(")") && IsMatchingParentheses(expression))
            {
                expression = expression.Substring(1, expression.Length - 2).Trim();
            }

            // OR (||) kontrolü
            int orIndex = FindOperatorPosition(expression, "||");
            if (orIndex != -1)
            {
                var leftStr = expression.Substring(0, orIndex);
                var rightStr = expression.Substring(orIndex + 2);

                var leftExpr = ParseExpressionWithParentheses(leftStr, entityType, param);
                var rightExpr = ParseExpressionWithParentheses(rightStr, entityType, param);
                return Expression.OrElse(leftExpr, rightExpr);
            }

            // AND (&&) kontrolü
            int andIndex = FindOperatorPosition(expression, "&&");
            if (andIndex != -1)
            {
                var leftStr = expression.Substring(0, andIndex);
                var rightStr = expression.Substring(andIndex + 2);

                var leftExpr = ParseExpressionWithParentheses(leftStr, entityType, param);
                var rightExpr = ParseExpressionWithParentheses(rightStr, entityType, param);
                return Expression.AndAlso(leftExpr, rightExpr);
            }

            var parameter = ParseStringToFilterParameter(expression);
            return BuildExpressionFromParameter(parameter, entityType, param);
        }

        private static int FindOperatorPosition(string expr, string op)
        {
            int parenthesesCount = 0;
            for (int i = 0; i < expr.Length - 1; i++)
            {
                if (expr[i] == '(') { parenthesesCount++; continue; }
                if (expr[i] == ')') { parenthesesCount--; continue; }

                if (parenthesesCount == 0)
                {
                    if (i > 0 && expr[i - 1] == '\\') continue;
                    if (expr.Substring(i, 2) == op) return i;
                }
            }
            return -1;
        }

        private static bool IsMatchingParentheses(string expr)
        {
            int count = 0;
            for (int i = 0; i < expr.Length; i++)
            {
                if (expr[i] == '(') count++;
                if (expr[i] == ')') count--;
                if (count == 0 && i < expr.Length - 1) return false;
            }
            return count == 0;
        }

        private static LingFilterParameter ParseStringToFilterParameter(string part)
        {
            if (part.Contains("[") && part.EndsWith("]") && !part.EndsWith("\\]") && !part.Contains("\\["))
            {
                int openBracket = part.IndexOf('[');
                int closeBracket = part.LastIndexOf(']');

                return new LingFilterParameter
                {
                    PropertyName = part.Substring(0, openBracket).Replace("=", "").Trim(),
                    Operator = "[]",
                    Value = part.Substring(openBracket + 1, closeBracket - openBracket - 1).Trim()
                };
            }

            var match = FilterRegex.Match(part);
            if (!match.Success)
                throw new ArgumentException($"Geçersiz filtre parçası formatı: '{part}'.");

            return new LingFilterParameter
            {
                PropertyName = match.Groups["prop"].Value,
                Operator = match.Groups["op"].Value,
                Value = match.Groups["val"].Value.Trim()
            };
        }

        private static Expression BuildExpressionFromParameter(LingFilterParameter parameter, Type entityType, ParameterExpression param)
        {
            // Reflection ile entity üzerindeki property'yi buluyoruz
            PropertyInfo propInfo = entityType.GetProperty(parameter.PropertyName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (propInfo == null)
                throw new ArgumentException($"'{entityType.Name}' sınıfında '{parameter.PropertyName}' özelliği bulunamadı.");

            Expression propertyAccessExpression = Expression.Property(param, propInfo);

            string normalizedOp = parameter.Operator.ToLower() switch
            {
                "contains" => "*=",
                "startswith" => "^=",
                "endswith" => "$=",
                "in" => "[]",
                "isnull" => "??",
                "isnotnull" => "!!",
                _ => parameter.Operator
            };

            string cleanValue = UnescapeString(parameter.Value);

            return normalizedOp switch
            {
                "[]" => BuildInOperatorExpression(propertyAccessExpression, propInfo.PropertyType, parameter.Value),

                // Duyarsız Aramalar (EF Core ve Bellek İçi için güvenli ToLower entegrasyonu)
                "*=" => BuildStringMethodExpression(propertyAccessExpression, "Contains", cleanValue, true),
                "^=" => BuildStringMethodExpression(propertyAccessExpression, "StartsWith", cleanValue, true),
                "$=" => BuildStringMethodExpression(propertyAccessExpression, "EndsWith", cleanValue, true),

                // Duyarlı Aramalar
                "*==" => BuildStringMethodExpression(propertyAccessExpression, "Contains", cleanValue, false),
                "^==" => BuildStringMethodExpression(propertyAccessExpression, "StartsWith", cleanValue, false),
                "$==" => BuildStringMethodExpression(propertyAccessExpression, "EndsWith", cleanValue, false),

                "??" => BuildNullOrWhiteSpaceExpression(propertyAccessExpression, true),
                "!!" => BuildNullOrWhiteSpaceExpression(propertyAccessExpression, false),

                _ => BuildStandardComparison(propertyAccessExpression, normalizedOp, cleanValue, propInfo.PropertyType)
            };
        }

        private static Expression BuildStandardComparison(Expression memberExpr, string op, string stringValue, Type targetType)
        {
            var underlyingType = Nullable.GetUnderlyingType(targetType) ?? targetType;
            object convertedValue;

            if (underlyingType.IsEnum)
                convertedValue = Enum.Parse(underlyingType, stringValue);
            else
                convertedValue = Convert.ChangeType(stringValue, underlyingType);

            var constantExpression = Expression.Constant(convertedValue, underlyingType);
            Expression rightExpr = targetType != underlyingType
                ? Expression.Convert(constantExpression, targetType)
                : (Expression)constantExpression;

            return op switch
            {
                "==" or "=" => Expression.Equal(memberExpr, rightExpr),
                "!=" => Expression.NotEqual(memberExpr, rightExpr),
                ">" => Expression.GreaterThan(memberExpr, rightExpr),
                ">=" => Expression.GreaterThanOrEqual(memberExpr, rightExpr),
                "<" => Expression.LessThan(memberExpr, rightExpr),
                "<=" => Expression.LessThanOrEqual(memberExpr, rightExpr),
                _ => throw new NotSupportedException($"'{op}' operatörü desteklenmiyor.")
            };
        }

        private static Expression BuildStringMethodExpression(Expression memberExpr, string methodName, string value, bool isInsensitive)
        {
            if (memberExpr.Type != typeof(string))
            {
                var toStringMethod = typeof(object).GetMethod("ToString", Type.EmptyTypes);
                memberExpr = Expression.Call(memberExpr, toStringMethod);
            }

            // EF Core uyumluluğu için StringComparison yerine aranan kelimeyi ve hedef kolonu .ToLower() yapıyoruz.
            // Bu yaklaşım hem veritabanlarında (SQL Server, PostgreSQL) hem de bellekte (LINQ to Objects) sorunsuz çalışır.
            if (isInsensitive)
            {
                var toLowerMethod = typeof(string).GetMethod("ToLower", Type.EmptyTypes);
                memberExpr = Expression.Call(memberExpr, toLowerMethod);
                value = value.ToLower();
            }

            var method = typeof(string).GetMethod(methodName, new[] { typeof(string) });
            var constant = Expression.Constant(value, typeof(string));

            var nullCheck = Expression.NotEqual(memberExpr, Expression.Constant(null, typeof(string)));
            var methodCall = Expression.Call(memberExpr, method, constant);

            return Expression.AndAlso(nullCheck, methodCall);
        }

        private static Expression BuildNullOrWhiteSpaceExpression(Expression memberExpr, bool shouldBeNullOrEmpty)
        {
            var method = typeof(string).GetMethod("IsNullOrWhiteSpace", new[] { typeof(string) });

            Expression stringExpr = memberExpr;
            if (memberExpr.Type != typeof(string))
            {
                var toStringMethod = typeof(object).GetMethod("ToString", Type.EmptyTypes);
                stringExpr = Expression.Call(memberExpr, toStringMethod);
            }

            var methodCall = Expression.Call(method, stringExpr);
            return shouldBeNullOrEmpty ? methodCall : Expression.Not(methodCall);
        }

        private static Expression BuildInOperatorExpression(Expression memberExpr, Type targetType, string commaSeparatedValues)
        {
            var underlyingType = Nullable.GetUnderlyingType(targetType) ?? targetType;
            var stringValues = Regex.Split(commaSeparatedValues, @"(?<!\\),");

            var listType = typeof(List<>).MakeGenericType(underlyingType);
            var listInstance = Activator.CreateInstance(listType);
            var addMethod = listType.GetMethod("Add");

            foreach (var val in stringValues)
            {
                string cleanVal = UnescapeString(val.Trim());
                object convertedValue = underlyingType.IsEnum ? Enum.Parse(underlyingType, cleanVal) : Convert.ChangeType(cleanVal, underlyingType);
                addMethod.Invoke(listInstance, new[] { convertedValue });
            }

            Expression leftExpr = memberExpr;
            if (memberExpr.Type != underlyingType)
            {
                leftExpr = Expression.Convert(memberExpr, underlyingType);
            }

            var containsMethod = listType.GetMethod("Contains", new[] { underlyingType });
            return Expression.Call(Expression.Constant(listInstance), containsMethod, leftExpr);
        }

        private static string UnescapeString(string value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            return Regex.Replace(value, @"\\(.)", match => match.Groups[1].Value);
        }
    }

    public static class LinqDynamicFilteringExtensions
    {
        /// <summary>
        /// IQueryable (Entity Framework / Veritabanı) katmanında dinamik filtreleme yapar.
        /// </summary>
        public static IQueryable<T> Where<T>(this IQueryable<T> source, string filterExpression)
        {
            if (string.IsNullOrWhiteSpace(filterExpression)) return source;
            var lambda = LinqDynamicFiltering.GetFilter<T>(filterExpression);
            return source.Where(lambda);
        }

        /// <summary>
        /// IEnumerable (Bellek içi List, Array) katmanında dinamik filtreleme yapar.
        /// </summary>
        public static IEnumerable<T> Where<T>(this IEnumerable<T> source, string filterExpression)
        {
            if (string.IsNullOrWhiteSpace(filterExpression)) return source;
            var lambda = LinqDynamicFiltering.GetFilter<T>(filterExpression).Compile(); // Önbellekten derleyip getirir
            return source.Where(lambda);
        }
    }
}
