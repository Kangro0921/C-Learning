using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TestAsync
{
    public class Program
    {
        public static  void Main(string[] args)
        {

            try
            {
                 DoSomething();
            }
            catch (Exception e)
            {
                Console.WriteLine(e);
                Console.ReadKey();
            }


        }
        public static async void DoSomething()  // 异常无法被调用方捕获,会导致进程崩溃
        {
            await Task.Delay(100);
            throw new Exception("boom"); // 谁也抓不到
        }
        public Task<string> GetValueAsync() => Task.FromResult("ni hao ");
    }
}
