using System;
using System.Reflection;
using System.Text;

namespace Vigie.Tests
{
    /// <summary>Lance chaque méthode publique statique des classes dont le nom finit par « Tests ».</summary>
    internal static class Program
    {
        private static int Main()
        {
            int passedCount = 0;
            int failedCount = 0;

            Console.OutputEncoding = Encoding.UTF8;
            foreach (Type testClass in Assembly.GetExecutingAssembly().GetTypes())
            {
                if (!testClass.Name.EndsWith("Tests", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (MethodInfo testMethod in testClass.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (RunTest(testClass, testMethod))
                    {
                        passedCount++;
                    }
                    else
                    {
                        failedCount++;
                    }
                }
            }

            Console.WriteLine(passedCount + " tests réussis, " + failedCount + " en échec.");
            if (failedCount > 0 || passedCount == 0)
            {
                return 1;
            }
            return 0;
        }

        private static bool RunTest(Type testClass, MethodInfo testMethod)
        {
            try
            {
                testMethod.Invoke(null, null);
                return true;
            }
            catch (TargetInvocationException exception)
            {
                Console.WriteLine("ÉCHEC " + testClass.Name + "." + testMethod.Name + " : " + exception.InnerException);
                return false;
            }
        }
    }

    internal static class Check
    {
        public static void Equal(object expected, object actual)
        {
            if (!Equals(expected, actual))
            {
                throw new InvalidOperationException("attendu <" + expected + ">, obtenu <" + actual + ">");
            }
        }

        public static void True(bool condition, string description)
        {
            if (!condition)
            {
                throw new InvalidOperationException("devrait être vrai : " + description);
            }
        }

        public static void False(bool condition, string description)
        {
            if (condition)
            {
                throw new InvalidOperationException("devrait être faux : " + description);
            }
        }
    }
}
