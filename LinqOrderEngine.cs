using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;

namespace DSO.Core.DynamicLinq
{
    public static class LinqOrderEngine
    {
        // Önbellek anahtarı hem T tipini hem de sıralama ifadesini içerir
        private static readonly ConcurrentDictionary<(Type Type, string Order), object> _orderCache = new();

        /// <summary>
        /// IQueryable veya IEnumerable için dize ifadesine göre dinamik sıralama Expression'ı üretir ve uygular.
        /// </summary>
        public static IQueryable<T> ApplyOrder<T>(IQueryable<T> source, string orderExpression)
        {
            if (string.IsNullOrWhiteSpace(orderExpression))
                return source;

            var cacheKey = (Type: typeof(T), Order: orderExpression.Replace(" ", ""));

            // Sıralama fonksiyonu bir kere oluşturulup derlendikten sonra cache'ten ışık hızında gelir
            var orderFunc = (Func<IQueryable<T>, IQueryable<T>>)_orderCache.GetOrAdd(cacheKey, _ =>
            {
                return BuildOrderFunction<T>(orderExpression);
            });

            return orderFunc(source);
        }

        private static Func<IQueryable<T>, IQueryable<T>> BuildOrderFunction<T>(string orderExpression)
        {
            var orderParts = orderExpression.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            var sortingSteps = new List<(PropertyInfo Property, bool IsDescending)>();

            foreach (var part in orderParts)
            {
                var segments = part.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                string propName = segments[0];
                bool isDescending = segments.Length > 1 && segments[1].Equals("DESC", StringComparison.OrdinalIgnoreCase);

                PropertyInfo propInfo = typeof(T).GetProperty(propName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (propInfo == null)
                    throw new ArgumentException($"'{typeof(T).Name}' sınıfında sıralama için kullanılacak '{propName}' özelliği bulunamadı.");

                sortingSteps.Add((propInfo, isDescending));
            }

            return sourceQuery =>
            {
                Expression currentExpression = sourceQuery.Expression;
                var param = Expression.Parameter(typeof(T), "x");

                for (int i = 0; i < sortingSteps.Count; i++)
                {
                    var step = sortingSteps[i];
                    bool isFirst = (i == 0);

                    // x => x.PropertyName ifadesini oluşturuyoruz
                    var propertyAccess = Expression.Property(param, step.Property);
                    var keySelector = Expression.Lambda(propertyAccess, param);

                    // Doğru sıralama metodunun adını belirliyoruz
                    string methodName;
                    if (isFirst)
                        methodName = step.IsDescending ? "OrderByDescending" : "OrderBy";
                    else
                        methodName = step.IsDescending ? "ThenByDescending" : "ThenBy";

                    // Queryable sınıfı üzerindeki generic sıralama metodunu yansıtıyoruz (Reflection)
                    // Sıralama metotları 2 parametre alır: Source (IQueryable) ve Lambda (Expression)
                    var method = typeof(Queryable)
                        .GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .First(m => m.Name == methodName && m.GetParameters().Length == 2)
                        .MakeGenericMethod(typeof(T), step.Property.PropertyType);

                    // Mevcut expression ağacına yeni sıralama çağrısını düğüm olarak ekliyoruz
                    currentExpression = Expression.Call(null, method, currentExpression, Expression.Quote(keySelector));
                }

                // Oluşturulan yeni Expression ağacını Query provider ile sarmalayıp geri dönüyoruz
                return sourceQuery.Provider.CreateQuery<T>(currentExpression);
            };
        }
    }

    public static class LinqOrderEngineExtensions
    {
        /// <summary>
        /// Entity Framework / Veritabanı sorguları (IQueryable) için dinamik çoklu sıralama uygular.
        /// Örnek: context.Products.OrderBy("Category ASC, Price DESC")
        /// </summary>
        public static IQueryable<T> OrderBy<T>(this IQueryable<T> source, string orderExpression)
        {
            return LinqOrderEngine.ApplyOrder(source, orderExpression);
        }

        /// <summary>
        /// Bellek içi koleksiyonlar (IEnumerable, List, Array) için dinamik çoklu sıralama uygular.
        /// </summary>
        public static IEnumerable<T> OrderBy<T>(this IEnumerable<T> source, string orderExpression)
        {
            if (string.IsNullOrWhiteSpace(orderExpression)) return source;

            // AsQueryable ile Expression ağacını işletip sonucu bellek içi enumerable olarak döner
            return LinqOrderEngine.ApplyOrder(source.AsQueryable(), orderExpression);
        }
    }
}
